#if MULTIROOM_V2
using SteamShelf.Rooms;
using SteamShelf.Save;
using UnityEngine;
using Link=BoxroomMultiRoom.ResidentStairConnection.Link;

namespace BoxroomMultiRoom;

internal sealed class BuildingIndex
{
    private readonly Dictionary<int,RoomStateSave> states=new();
    private readonly Dictionary<int,DateTime> lastWrites=new();
    internal RoomStateSave Get(int slot)
    {
        if(!states.TryGetValue(slot,out var state))
        {
            try
            {
                var path=ResidentStairConnection.SavePath(slot);
                var timestamp=System.IO.File.GetLastWriteTimeUtc(path);
                state=ResidentStairConnection.ReadRoom(slot);
                if(state!=null && timestamp!=System.IO.File.GetLastWriteTimeUtc(path))state=null;
                lastWrites[slot]=timestamp;
            }
            catch(Exception) {state=null;}
            states[slot]=state;
        }
        return state;
    }
    internal bool StillCurrent(int slot)=>lastWrites.TryGetValue(slot,out var stamp) &&
        stamp==System.IO.File.GetLastWriteTimeUtc(ResidentStairConnection.SavePath(slot));

    private IEnumerable<(int X,int Z)> Footprint(int slot)
    {
        var grid=Get(slot)?.RoomLayout;
        if(grid==null)yield break;
        for(int x=0;x<grid.GetLength(0);x++)for(int z=0;z<grid.GetLength(1);z++)
            if(grid[x,z]?.RoomID>0)yield return (x,z);
    }

    private static bool ExtantDoor(RoomStateSave room,DoorEndpoint end)=>
        room?.Doors?.Any(d=>d!=null && d.Position.x==end.X && d.Position.y==end.Y && d.Facing==end.Facing)==true;

    internal RoomGraphPlan Plan(int initial,Link proposed=null)
    {
        var edges=new List<RoomGraphEdge>();
        var stairLinks=MultiRoomStairs.Read();
        if(proposed!=null)stairLinks.Add(proposed);
        void AddStair(Link link,bool legacy)
        {
            if(!MultiRoomStairs.Valid(link))return;
            var a=link.Lower; var b=link.Upper;
            var lower=Get(a.Slot); var upper=Get(b.Slot);
            if(!MultiRoomStairs.Fits(lower?.RoomLayout,a) || !MultiRoomStairs.Fits(upper?.RoomLayout,b))return;
            PlaceableSaveState left=null,right=null;
            if(legacy)
            {
                left=ResidentStairConnection.Find(lower,a,ResidentStairCatalogue.UpId);
                right=ResidentStairConnection.Find(upper,b,ResidentStairCatalogue.DownId);
                if(left==null || right==null)return;
            }
            else if(a.Stamp<=0 || b.Stamp<=0 || a.Stamp!=ResidentStairConnection.RoomStamp(a.Slot) ||
                b.Stamp!=ResidentStairConnection.RoomStamp(b.Slot))return;
            edges.Add(new RoomGraphEdge{From=a.Slot,To=b.Slot,Alignment=new(a.X-b.X,a.Z-b.Z,1),
                Data=new ResidentStairConnection(link,left,right)});
        }
        foreach(var link in MultiRoomStairs.SafeLegacy())AddStair(link,true);
        foreach(var link in stairLinks)AddStair(link,false);
        foreach(var link in DoorLinkManager.Links)
        {
            if(link?.TwoWay!=true || link.Source is not {} a || link.Target is not {} b ||
                a.Slot<0 || b.Slot<0 || a.Slot==b.Slot ||
                (int)a.Facing<0 || (int)a.Facing>3 || (int)b.Facing<0 || (int)b.Facing>3 ||
                !DoorLinkManager.TryGetTarget(a,out var forward) || forward.Key!=b.Key ||
                !DoorLinkManager.TryGetTarget(b,out var back) || back.Key!=a.Key)continue;
            var direction=GridUtility.FacingToDirection(a.Facing);
            if(direction+GridUtility.FacingToDirection(b.Facing)!=Vector2Int.zero ||
                !ExtantDoor(Get(a.Slot),a) || !ExtantDoor(Get(b.Slot),b))continue;
            edges.Add(new RoomGraphEdge{From=a.Slot,To=b.Slot,
                Alignment=new(a.X+direction.x-b.X,a.Y+direction.y-b.Y),Data=link});
        }
        foreach(var (from,to) in ElevatorRuntime.ResidentRouteLinks())
            edges.Add(new RoomGraphEdge{From=from,To=to});
        return RoomGraphPlan.Make(initial,Footprint,edges);
    }
}
#endif
