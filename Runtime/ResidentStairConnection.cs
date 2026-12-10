#if MULTIROOM_V2
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SteamShelf.Save;
using UnityEngine;

namespace BoxroomMultiRoom;

// Read the existing stair arrangement; the saved token on each room's
// actual staircase is the link identity, not a slot number or hardcoded tile.
internal sealed class ResidentStairConnection
{
    internal sealed class Link
    {
        public End Lower {get;set;}
        public End Upper {get;set;}
    }
    internal sealed class End
    {
        public int Slot {get;set;}
        public int X {get;set;}
        public int Z {get;set;}
        public float Yaw {get;set;}
        public bool Up {get;set;}
        public string Token {get;set;}
        public long Stamp {get;set;}
    }


    internal Vector2Int Lower {get;}
    internal Vector2Int Upper {get;}
    internal Vector2Int RisingDirection {get;}
    internal int LowerSourceSlot {get;}
    internal int UpperSourceSlot {get;}
    internal string StairFinish {get;}
    internal string RailFinish {get;}

    internal string Key {get;}
    internal ResidentStairConnection(Link link,PlaceableSaveState lower,PlaceableSaveState upper)
    {
        Key=link.Lower.Token;
        Lower=new(link.Lower.X,link.Lower.Z);
        Upper=new(link.Upper.X,link.Upper.Z);
        LowerSourceSlot=link.Lower.Slot; UpperSourceSlot=link.Upper.Slot;
        float yaw=Mathf.Round(link.Lower.Yaw/90f)*90f*Mathf.Deg2Rad;
        RisingDirection=new(Mathf.RoundToInt(-Mathf.Cos(yaw)),Mathf.RoundToInt(Mathf.Sin(yaw)));
        // One flight, one finish. Lower endpoint is authoritative; recover
        // older upper-only paint without writing either native record.
        StairFinish=Property(lower?.CustomData,"stairFinish")??Property(upper?.CustomData,"stairFinish");
        RailFinish=Property(lower?.CustomData,"railFinish")??Property(upper?.CustomData,"railFinish");
    }

    internal static string SavePath(int slot) => Path.Combine(Application.persistentDataPath,"Saves",$"Slot_{slot}","RoomState.json");
    internal static long RoomStamp(int slot)
    {
        var d = new DirectoryInfo(Path.GetDirectoryName(SavePath(slot)));
        return d.Exists && File.Exists(SavePath(slot)) ? d.CreationTimeUtc.Ticks : 0;
    }

    internal static RoomStateSave ReadRoom(int slot)
    {
        if(slot<0)return null;
        var room=new FileInfo(SavePath(slot));
        return room.Exists && room.Length>0 ?
            JsonConvert.DeserializeObject<RoomStateSave>(File.ReadAllText(room.FullName),
                new JsonSerializerSettings{TypeNameHandling=TypeNameHandling.None,MaxDepth=48}) : null;
    }

    internal static List<Link> LegacyLinks()
    {
        var path=Path.Combine(Application.persistentDataPath,"GhostRoom","StairLinks-v1.json");
        var file=new FileInfo(path);
        if(!file.Exists || file.Length<=0)return new();
        return JsonConvert.DeserializeObject<List<Link>>(File.ReadAllText(path),
            new JsonSerializerSettings{TypeNameHandling=TypeNameHandling.None,MaxDepth=12}) ?? new();
    }

    internal static bool Cardinal(float yaw)=>yaw>=0 && yaw<360 &&
        Mathf.Abs(Mathf.DeltaAngle(yaw,Mathf.Round(yaw/90f)*90f))<=4f;
    internal static PlaceableSaveState Find(RoomStateSave room,End end,string name)
    {
        if(!Guid.TryParseExact(end.Token,"N",out _) || room?.PlacedObjects==null || room.RoomLayout==null ||
           end.X<1 || end.Z<1 || end.X>=room.RoomLayout.GetLength(0)-1 || end.Z>=room.RoomLayout.GetLength(1)-1)
            return null;
        var records=room.PlacedObjects.Where(r=>r!=null && r.ID==name &&
            (r.CustomData==end.Token || Property(r.CustomData,"ghostRoomStairId")==end.Token) &&
            Mathf.Abs(r.Position.ToVector3().x-end.X)<=.16f && Mathf.Abs(r.Position.ToVector3().z-end.Z)<=.16f &&
            Mathf.Abs(r.Position.ToVector3().y)<=.12f && Vector3.Distance(r.Scale.ToVector3(),Vector3.one)<=.035f &&
            Quaternion.Angle(r.Rotation.ToQuaternion(),Quaternion.Euler(0,end.Yaw,0))<=4f).ToArray();
        return records.Length==1 ? records[0] : null;
    }

    private static string Property(string json,string key)
    {
        if(string.IsNullOrEmpty(json) || !json.StartsWith("{",StringComparison.Ordinal))return null;
        try
        {
            var value=JObject.Parse(json)[key];
            return value?.Type==JTokenType.String ? (string)value : null;
        }
        catch(JsonException){return null;}
    }
}
#endif
