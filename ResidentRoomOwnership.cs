using System;
using System.Collections.Generic;

namespace BoxroomMultiRoom;

internal enum ResidentTravel { Stairs, PhysicalOpening, ViewOnly, Elevator, Legacy }
internal enum ResidentHandoff { Ignored, WaitingForConstruction, Activate, LegacySwitch }

// The engine adapter must synchronously bind the target gameplay systems or
// restore every original binding and return false. Do not await in this step.
internal sealed class ResidentRoomOwnership
{
    private readonly Dictionary<int, long> ready = new();
    private readonly Dictionary<int, long> building = new();
    private bool committing;

    internal int ActiveSlot { get; private set; }
    internal long ActiveStamp { get; private set; }
    internal long Epoch { get; private set; }
    internal ResidentRoomOwnership(int slot, long stamp)
    {
        if (slot < 0 || stamp <= 0) throw new ArgumentOutOfRangeException(nameof(slot));
        ActiveSlot=slot;
        ActiveStamp=stamp;
        ready.Add(slot,stamp);
    }

    internal bool BeginConstruction(int slot, long stamp)
    {
        if (committing || slot < 0 || stamp <= 0 || slot == ActiveSlot || building.ContainsKey(slot) || ready.ContainsKey(slot)) return false;
        building.Add(slot,stamp);
        return true;
    }

    internal bool EndConstruction(int slot, long stamp, bool success)
    {
        if (committing || !building.TryGetValue(slot,out long expected) || expected != stamp) return false;
        building.Remove(slot);
        if (success) ready[slot]=stamp;
        return true;
    }

    internal bool Forget(int slot, long stamp)
    {
        if (committing || slot==ActiveSlot) return false;
        if (ready.TryGetValue(slot,out var present) && present==stamp) return ready.Remove(slot);
        return building.TryGetValue(slot,out present) && present==stamp && building.Remove(slot);
    }

    internal bool IsResident(int slot,long stamp) => ready.TryGetValue(slot,out var present) && present==stamp;

    internal ResidentHandoff Decide(int from,long fromStamp,int to,long toStamp, ResidentTravel travel,bool atDestination)
    {
        if (committing || from!=ActiveSlot || fromStamp!=ActiveStamp || to<0 || from==to || toStamp<=0 ||
            travel==ResidentTravel.ViewOnly) return ResidentHandoff.Ignored;
        if (travel==ResidentTravel.Legacy) return ResidentHandoff.LegacySwitch;
        if (travel is ResidentTravel.Stairs or ResidentTravel.PhysicalOpening && !atDestination)
            return ResidentHandoff.Ignored;
        if (IsResident(to,toStamp)) return ResidentHandoff.Activate;
        return ResidentHandoff.WaitingForConstruction;
    }

    internal bool Activate(int from,long fromStamp,int to,long toStamp,ResidentTravel kind,bool atDestination,
        Func<bool> tryBind)
    {
        if (Decide(from,fromStamp,to,toStamp,kind,atDestination)!=ResidentHandoff.Activate) return false;
        committing=true;
        try
        {
            if (!tryBind()) return false;
            ActiveSlot=to; ActiveStamp=toStamp; Epoch++;
            return true;
        }
        finally { committing=false; }
    }

    internal bool CanInteract(int slot,long stamp,long epoch) =>
        !committing && ActiveSlot==slot && ActiveStamp==stamp && Epoch==epoch;
}

// One gate per directed physical connection. Keep the crossing pending across a
// step/jump until the feet settle on the destination or leave its landing.
internal sealed class LandingCrossing
{
    internal const float DeadBand=.07f;
    private bool approached, pending;
    internal bool Sample(float distance,bool withinConnector,bool insideLanding,bool supportedByDestination)
    {
        if (!withinConnector || float.IsNaN(distance) || float.IsInfinity(distance))
        {
            approached=false; pending=false;
            return false;
        }
        if (distance < -DeadBand) { approached=true; pending=false; }
        if (approached && distance > DeadBand) pending=true;
        if (!pending || distance <= DeadBand || !insideLanding || !supportedByDestination) return false;
        approached=false; pending=false;
        return true;
    }
}
