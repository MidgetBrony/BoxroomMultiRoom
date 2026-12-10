#if MULTIROOM_V2
using System.IO;
using Newtonsoft.Json;
using SteamShelf;
using SteamShelf.Items;
using SteamShelf.Placeables;
using SteamShelf.PlayerTools;
using SteamShelf.Rooms;
using SteamShelf.Save;
using SteamShelf.UI;
using UnityEngine.SceneManagement;
using UnityEngine;
using Link=BoxroomMultiRoom.ResidentStairConnection.Link;
using End=BoxroomMultiRoom.ResidentStairConnection.End;

namespace BoxroomMultiRoom;

internal static class MultiRoomStairs
{
    private static string PathForLinks=>Path.Combine(Application.persistentDataPath,"MultiRoom","StairLinks-v2.json");
    private static (End Source,int Target,long Stamp,int Scene)? draft;
    private static bool offered;
    private static (int Slot, Link Pair)? validating;
    internal static Link Candidate(int slot)=>validating is { } p && p.Slot==slot ? p.Pair : null;
    internal static void FinishValidation(Link candidate,bool success)
    {
        if(validating is not { } p || p.Pair!=candidate)return;
        validating=null;
        if(!success)return;
        var links=Read();
        links.Add(candidate);
        Store(links);
        nextRead=0;
        LinkMenu.ShowMessage("Stairs linked.");
    }
    internal static bool TryGetDraftYaw(PlaceableData item,out float yaw)
    {
        yaw=0;
        if(draft is not { } d || !SaveManager.HasInstance() || SaveManager.Instance.CurrentSlot!=d.Target ||
           SceneManager.GetActiveScene().handle==d.Scene ||
           item?.ID!=(d.Source.Up ? ResidentStairCatalogue.DownId : ResidentStairCatalogue.UpId))return false;
        yaw=d.Source.Yaw;
        return true;
    }
    internal static bool IsDraft=>draft.HasValue;

    internal static List<Link> Read()
    {
        var f=new FileInfo(PathForLinks);
        if(!f.Exists)return new();
        return JsonConvert.DeserializeObject<List<Link>>(File.ReadAllText(f.FullName),
            new JsonSerializerSettings{TypeNameHandling=TypeNameHandling.None,MaxDepth=12})
            ?? throw new InvalidDataException("The MultiRoom stair links file is empty.");
    }

    internal static bool Valid(Link link) =>
        link?.Lower!=null && link.Upper!=null && link.Lower.Up && !link.Upper.Up &&
        link.Lower.Slot>=0 && link.Upper.Slot>=0 && link.Lower.Slot!=link.Upper.Slot &&
        ResidentStairConnection.Cardinal(link.Lower.Yaw) && ResidentStairConnection.Cardinal(link.Upper.Yaw) &&
        Mathf.Abs(Mathf.DeltaAngle(link.Lower.Yaw,link.Upper.Yaw))<4f &&
        Guid.TryParseExact(link.Lower.Token,"N",out _) && Guid.TryParseExact(link.Upper.Token,"N",out _);

    internal static Vector2Int Direction(float yaw)
    {
        float a=Mathf.Round(yaw/90)*90*Mathf.Deg2Rad;
        return new(Mathf.RoundToInt(-Mathf.Cos(a)),Mathf.RoundToInt(Mathf.Sin(a)));
    }

    internal static bool Fits(RoomBlock[,] g,End end)
    {
        if(g==null || end.X<1 || end.Z<1 || end.X>=g.GetLength(0)-1 || end.Z>=g.GetLength(1)-1)return false;
        var landing=(end.Up ? -2 : 2)*Direction(end.Yaw);
        int room=g[end.X,end.Z]?.RoomID??0;
        if(room<=0)return false;
        for(int x=-2;x<=2;x++)for(int z=-2;z<=2;z++)
        {
            if((Math.Abs(x)==2 || Math.Abs(z)==2) && new Vector2Int(x,z)!=landing)continue;
            int a=end.X+x,b=end.Z+z;
            if(a<0 || b<0 || a>=g.GetLength(0) || b>=g.GetLength(1) || g[a,b]?.RoomID!=room)return false;
        }
        return true;
    }

    private static bool Overlap(End a,End b)
    {
        // The footprint includes the approach tile, not just the opening.
        if(a.Slot!=b.Slot)return false;
        var da=(a.Up ? -2 : 2)*Direction(a.Yaw);
        var db=(b.Up ? -2 : 2)*Direction(b.Yaw);
        bool Box(int x,int z)=>Math.Abs(x)<=1 && Math.Abs(z)<=1;
        int dx=a.X-b.X,dz=a.Z-b.Z;
        return Math.Abs(dx)<=2 && Math.Abs(dz)<=2 ||
            Box(dx+da.x,dz+da.y) || Box(dx-db.x,dz-db.y) ||
            dx+da.x==db.x && dz+da.y==db.y;
    }

    internal static bool CanPlace(End at,RoomBlock[,] grid,IEnumerable<Link> links)
    {
        if(!Fits(grid,at))return false;
        foreach(var l in links.Where(Valid))
            if(Overlap(at,l.Lower)||Overlap(at,l.Upper))return false;
        return true;
    }

    internal static End GetPose(PlaceableData item,ObjectPlacer placer,bool commit=false)
    {
        var local=ResidentBuilding.ToLocal(placer.PreviewPosition);
        if(Mathf.Abs(local.y)>.15f)return null;
        return new End {
            Slot=SaveManager.Instance.CurrentSlot, X=Mathf.RoundToInt(local.x), Z=Mathf.RoundToInt(local.z),
            Yaw=Mathf.Repeat(Mathf.Round(placer.PreviewRotation.eulerAngles.y/90f)*90f,360),
            Up=item.ID==ResidentStairCatalogue.UpId, Token=commit ? Guid.NewGuid().ToString("N") : null
        };
    }

    internal static bool ColourValid(End at)
    {
        if(at==null || !RoomDataManager.HasInstance() || at.Slot<0)return false;
        if(draft is { } p && (p.Target!=at.Slot || at.Up==p.Source.Up ||
            Mathf.Abs(Mathf.DeltaAngle(at.Yaw,p.Source.Yaw))>4f))return false;
        // Cached for the preview only. Commit re-reads the latest on-disk links.
        return CanPlace(at,RoomDataManager.Instance.Grid,PreviewLinks());
    }

    private static float nextRead;
    private static List<Link> previewLinks=new();
    private static List<Link> PreviewLinks()
    {
        if(Time.unscaledTime>=nextRead)
        {
            try { previewLinks=ActiveLinks(Read()); }
            catch { previewLinks=new(); }
            nextRead=Time.unscaledTime+1f;
        }
        return previewLinks;
    }

    private static List<Link> ActiveLinks(IEnumerable<Link> authored)
    {
        bool Current(End e)=>e.Stamp>0 && e.Stamp==ResidentStairConnection.RoomStamp(e.Slot);
        var valid=authored.Where(l=>Valid(l) && Current(l.Lower) && Current(l.Upper)).ToList();
        var index=new BuildingIndex();
        foreach(var old in SafeLegacy().Where(Valid))
            if(ResidentStairConnection.Find(index.Get(old.Lower.Slot),old.Lower,ResidentStairCatalogue.UpId)!=null &&
               ResidentStairConnection.Find(index.Get(old.Upper.Slot),old.Upper,ResidentStairCatalogue.DownId)!=null)
                valid.Add(old);
        return valid;
    }

    internal static List<Link> SafeLegacy()
    {
        try { return ResidentStairConnection.LegacyLinks(); } catch { return new(); }
    }

    internal static void Place(End at)
    {
        if(at==null || validating.HasValue || !SaveManager.HasInstance() || !RoomDataManager.HasInstance())return;
        try
        {
            var mine=Read();
            var all=ActiveLinks(mine);
            if(!CanPlace(at,RoomDataManager.Instance.Grid,all))return;
            SaveManager.Instance.SaveAllData();
            at.Stamp=ResidentStairConnection.RoomStamp(at.Slot);
            var saved=ResidentStairConnection.ReadRoom(at.Slot);
            if(at.Stamp<=0 || saved==null || !Fits(saved.RoomLayout,at))
                throw new IOException("Save this room before linking the stairs.");
            if(draft is { } d && d.Target==at.Slot)
            {
                if(at.Up==d.Source.Up || Mathf.Abs(Mathf.DeltaAngle(at.Yaw,d.Source.Yaw))>4f)
                    throw new InvalidOperationException("Place the opposite stair, facing the same way.");
                if(ResidentStairConnection.RoomStamp(d.Source.Slot)!=d.Source.Stamp || at.Stamp!=d.Stamp ||
                    !CanPlace(d.Source,ResidentStairConnection.ReadRoom(d.Source.Slot)?.RoomLayout,all))
                    throw new InvalidOperationException("The first landing changed. Start the link again.");
                var candidate=at.Up ? new Link{Lower=at,Upper=d.Source} : new Link{Lower=d.Source,Upper=at};
                var plan=new BuildingIndex().Plan(at.Slot,candidate);
                if(!plan.Physical.Any(e=>e.Data is ResidentStairConnection route && route.Key==candidate.Lower.Token))
                    throw new InvalidOperationException("Those stairs would overlap rooms or conflict with an existing connection. Try another landing.");
                validating=(at.Slot,candidate);
                try
                {
                    PlayerToolController.Instance.SetCurrentItem(null);
                    if(!ResidentBuilding.ReloadForNewConnection())
                        throw new IOException("Could not prepare the rooms for stair validation.");
                    draft=null;
                    nextRead=0;
                }
                catch {validating=null;throw;}
                return;
            }
            draft=null;
            LinkMenu.OpenRoomPicker("Link stairs",at.Slot,selected=>{
                long stamp=ResidentStairConnection.RoomStamp(selected);
                if(stamp<=0)return;
                offered=false;
                draft=(at,selected,stamp,SceneManager.GetActiveScene().handle);
                PlayerToolController.Instance.SetCurrentItem(null);
                if(!Core.LoadSlot(selected))draft=null;

            },slot=>ResidentStairConnection.RoomStamp(slot)>0);
        }
        catch(Exception ex){LinkMenu.ShowMessage(ex.GetBaseException().Message);}
    }

    internal static void Observe(int slot)
    {
        if(draft is not { } d || SceneManager.GetActiveScene().handle==d.Scene)return;
        if(slot!=d.Target || ResidentStairConnection.RoomStamp(slot)!=d.Stamp ||
           UnityEngine.InputSystem.Keyboard.current?.escapeKey.wasPressedThisFrame==true ||
           UnityEngine.InputSystem.Gamepad.current?.buttonEast.wasPressedThisFrame==true)
        {
            draft=null;
            offered=false;
            return;
        }
        if(offered || !PlayerToolController.HasInstance() || !PlaceableManager.HasInstance() ||
           !PlaceableManager.Instance.HasLoadedData || !MenuManager.HasInstance() ||
           MenuManager.Instance.CurrentMenu==null)return;
        var item=PlaceableManager.Instance.GetDataByID(d.Source.Up ? ResidentStairCatalogue.DownId : ResidentStairCatalogue.UpId);
        if(item==null){draft=null;LinkMenu.ShowMessage("Could not load the opposite staircase.");return;}
        var menu=MenuManager.Instance;
        if(menu.CurrentMenu is not Menu_BuildMode)
        {
            // Wait until Main is ready. Open the normal Build Mode without
            // assigning over one of the destination's saved toolbar slots.
            if(menu.CurrentMenu is Menu_HUD)menu.OpenMenu("BuildMode");
            return;
        }
        offered=true;
        var controller=PlayerToolController.Instance;
        if(controller.CurrentItem==item)controller.SetActiveTool(item.ToolType,true);
        else controller.SetCurrentItem(item);
        LinkMenu.ShowMessage($"Place {item.DisplayName} to finish the link.");
    }

    private static void Store(List<Link> links)
    {
        string path=PathForLinks;
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(temp,JsonConvert.SerializeObject(links,Formatting.Indented));
            if(File.Exists(path))File.Replace(temp,path,path+".bak");else File.Move(temp,path);
        }
        finally { if(File.Exists(temp))File.Delete(temp); }
    }
}
#endif
