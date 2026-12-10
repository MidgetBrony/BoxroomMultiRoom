using Newtonsoft.Json;

namespace BoxroomMultiRoom;

internal sealed class ElevatorStop
{
    public string Id = Guid.NewGuid().ToString("N");
    public string Route;
    public string Label;
    public int Order;
    public int Slot, X, Z, Facing;
    public float Along, Depth;
    public long RoomStamp;
    // BOXROOM Facing order is North, East, South, West. Exit away from that wall.
    internal const float CallPanelStandOff = .022f;
    internal static float CallPanelSide(float sourceX) => sourceX < 0 ? -.835f : .835f;

    internal static float ExitYaw(int wallFacing) => ((wallFacing + 2) % 4) * 90f;
}

internal sealed class ElevatorRoute
{
    public string Id = Guid.NewGuid().ToString("N");
    public string Name;
}

internal sealed class ElevatorData
{
    public int Version = 1;
    public List<ElevatorRoute> Routes = new();
    public List<ElevatorStop> Stops = new();

    public bool Overlaps(ElevatorStop stop) => Stops.Any(s =>
        s.Slot == stop.Slot && s.RoomStamp == stop.RoomStamp && s.Facing == stop.Facing &&
        ((s.Facing % 2 == 0 && s.Z == stop.Z && Math.Abs(s.X + s.Along - stop.X - stop.Along) < 1.65f) ||
         (s.Facing % 2 != 0 && s.X == stop.X && Math.Abs(s.Z + s.Along - stop.Z - stop.Along) < 1.65f)));

    public bool CanAdd(ElevatorStop stop, Func<int, long> roomStamp) =>
        stop != null && stop.RoomStamp > 0 && roomStamp(stop.Slot) == stop.RoomStamp &&
        Routes.Any(r => r.Id == stop.Route) && !Overlaps(stop) &&
        !Stops.Any(s => s.Slot == stop.Slot && s.RoomStamp == stop.RoomStamp && s.Route == stop.Route);

    public IEnumerable<ElevatorStop> Destinations(ElevatorStop from, Func<int, long> roomStamp) =>
        Stops.Where(s => s.Route == from.Route && s.Slot != from.Slot &&
                         s.RoomStamp > 0 && s.RoomStamp == roomStamp(s.Slot))
             .OrderBy(s => s.Order).ThenBy(s => s.Label, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Slot);

    public void Validate()
    {
        if (Version != 1 || Routes == null || Stops == null
            || Routes.Any(r => r == null || !Guid.TryParseExact(r.Id, "N", out _) || string.IsNullOrWhiteSpace(r.Name))
            || Routes.Select(r => r.Id).Distinct().Count() != Routes.Count
            || Stops.Any(s => s == null || !Guid.TryParseExact(s.Id, "N", out _) || s.Facing < 0 || s.Facing > 3 ||
                s.Slot < 0 || s.RoomStamp <= 0 || !float.IsFinite(s.Along) || Math.Abs(s.Along) > .5f ||
                !float.IsFinite(s.Depth) || s.Depth < -.15f || s.Depth > .22f || string.IsNullOrWhiteSpace(s.Label) ||
                !Routes.Any(r => r.Id == s.Route))
            || Stops.Select(s => s.Id).Distinct().Count() != Stops.Count
            || Stops.GroupBy(s => (s.Route, s.Slot, s.RoomStamp)).Any(g => g.Count() != 1))
            throw new InvalidDataException("Invalid elevator route data.");
    }
}

internal sealed class ElevatorStore
{
    private readonly string path;
    public ElevatorData Data { get; private set; } = new();
    public bool ReadOnly { get; private set; }

    public ElevatorStore(string path) { this.path = path; }

    public void Load()
    {
        if (!File.Exists(path)) return;
        try
        {
            var data = JsonConvert.DeserializeObject<ElevatorData>(File.ReadAllText(path));
            (data ?? throw new InvalidDataException("Empty elevator route data.")).Validate();
            Data = data;
        }
        catch { ReadOnly = true; throw; }
    }

    // Commit a copy, so a failed disk write never leaves an active unsaved stop.
    public void Change(Action<ElevatorData> edit)
    {
        if (ReadOnly) throw new IOException("The elevator route file could not be read safely.");
        var copy = JsonConvert.DeserializeObject<ElevatorData>(JsonConvert.SerializeObject(Data));
        edit(copy);
        copy.Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temp = path + ".new";
        File.WriteAllText(temp, JsonConvert.SerializeObject(copy, Formatting.Indented));
        if (File.Exists(path)) File.Replace(temp, path, path + ".bak");
        else File.Move(temp, path);
        Data = copy;
    }
}
