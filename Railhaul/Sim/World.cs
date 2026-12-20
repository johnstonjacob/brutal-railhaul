namespace Railhaul.Sim;

/// <summary>
/// The whole game state and its rules: terrain, towns, industries, track, stations, trains and money.
/// No graphics or input here, so it runs headless in --selftest. Player actions return null on success or an error
/// message for the HUD. Saving and loading live in SaveGame.cs (same partial class).
/// </summary>
public sealed partial class World
{
    // ---- tuning --------------------------------------------------------------------------------------------------
    public const float MonthSeconds = 10f;
    public const float DaySeconds = 40f; // one day/night cycle (purely visual)
    public const int StartYear = 1950;
    public const long StartMoney = 100_000;
    public const long Goal = 1_000_000;
    public const int RailCost = 100; // per new track segment
    public const int ClearForestCost = 40;
    public const int BridgeCost = 350; // per water tile
    public const int StationCost = 2_500;
    public const int BulldozeCost = 20;
    public const int DemolishHouseCost = 1_500;
    public const float LoadSeconds = 1.2f;

    static readonly string[] MonthNames = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];

    static readonly string[] Places =
    [
        "ASHFORD", "BROOKVALE", "COLDWATER", "DUNMORE", "ELMSTEAD", "FERNHILL", "GREYWICK", "HOLLINS", "IRONBRIDGE",
        "KESTON", "LOWMOOR", "MARLOW", "NETHERBY", "OAKRIDGE", "PENROSE", "REDCLIFF", "STANWAY", "THORNBURY", "UPTON",
        "WILLOWDALE",
    ];

    // ---- state ---------------------------------------------------------------------------------------------------
    public int Size { get; }
    public int Seed { get; }
    public Terrain[,] Terrain { get; }
    public byte[,] Rail { get; }
    public bool[,] Road { get; }
    public int[,] StationAt { get; }
    public int[,] IndustryAt { get; }
    public House?[,] HouseAt { get; }
    /// <summary>Id of the train that has reserved a track tile, or 0. Station tiles are never reserved.</summary>
    public int[,] ReservedBy { get; }
    public List<Industry> Industries { get; } = [];
    public List<Town> Towns { get; } = [];
    public List<Station> Stations { get; } = [];
    public List<Train> Trains { get; } = [];
    public long Money { get; private set; }
    public float Time { get; private set; }

    /// <summary>Income and expenses of each finished month, oldest first (up to 36).</summary>
    public List<(long Income, long Expense)> History { get; } = [];
    public long IncomeThisMonth { get; private set; }
    public long ExpenseThisMonth { get; private set; }
    public bool GoalReached { get; private set; }
    public float GoalTime { get; private set; } = -100;

    /// <summary>Messages for the HUD, newest last.</summary>
    public List<(float Time, string Text)> Messages { get; } = [];

    /// <summary>Floating "+$1,234" texts at a tile, for the HUD.</summary>
    public List<(float Time, float X, float Y, string Text)> Popups { get; } = [];

    Random _rng;
    int _nextStationId, _nextTrainId = 1, _lastQuarter;

    public int MonthIndex => (int)(Time / MonthSeconds);
    public int Year => StartYear + MonthIndex / 12;
    public string DateText => $"{MonthNames[MonthIndex % 12]} {Year}";

    /// <summary>0..1 through the day: 0.25 sunrise, 0.5 noon, 0.75 sunset. Starts mid-morning.</summary>
    public float DayPhase => (Time / DaySeconds + 0.35f) % 1f;

    /// <summary>Index into <see cref="TrainModel.All"/> of the newest locomotive on sale this year.</summary>
    public int BestModel
    {
        get
        {
            var best = 0;
            for (var i = 0; i < TrainModel.All.Length; i++)
                if (TrainModel.All[i].Year <= Year)
                    best = i;
            return best;
        }
    }

    World(int size, int seed)
    {
        Size = size;
        Seed = seed;
        Terrain = new Terrain[size, size];
        Rail = new byte[size, size];
        Road = new bool[size, size];
        StationAt = new int[size, size];
        IndustryAt = new int[size, size];
        HouseAt = new House?[size, size];
        ReservedBy = new int[size, size];
        for (var x = 0; x < size; x++)
        for (var y = 0; y < size; y++)
            StationAt[x, y] = IndustryAt[x, y] = -1;
        Money = StartMoney;
        _rng = new Random(seed);
    }

    // ---- creation ------------------------------------------------------------------------------------------------

    /// <summary>Flat grass, no towns or industries: for tests.</summary>
    public static World CreateEmpty(int size, int seed = 1) => new(size, seed);

    public static World Generate(int seed, int size = 80)
    {
        var w = new World(size, seed);
        var rng = w._rng;
        var height = Noise(rng, size, 18, 7);
        var trees = Noise(rng, size, 9, 4);
        for (var x = 0; x < size; x++)
        for (var y = 0; y < size; y++)
            w.Terrain[x, y] = height[x, y] < 0.3f ? Sim.Terrain.Water : trees[x, y] > 0.6f ? Sim.Terrain.Forest : Sim.Terrain.Grass;

        // Towns first, spread out, on dry land.
        var names = Places.OrderBy(_ => rng.Next()).ToList();
        for (var i = 0; i < 5; i++)
        {
            for (var attempt = 0; attempt < 4000; attempt++)
            {
                var c = new Point(rng.Next(6, size - 6), rng.Next(6, size - 6));
                var spacing = attempt < 2500 ? 20 : 13;
                if (w.Towns.Any(t => t.Center.Chebyshev(c) < spacing) || w.CountWater(c.X, c.Y, 2) > 0)
                    continue;
                w.GrowTown(w.AddTown(names[i], c), 12 + rng.Next(8), instant: true);
                break;
            }
        }

        // Then industries, away from the towns, named after the nearest one.
        IndustryKind[] kinds =
        [
            IndustryKind.CoalMine, IndustryKind.PowerPlant, IndustryKind.LumberCamp, IndustryKind.Sawmill,
            IndustryKind.Farm, IndustryKind.FoodPlant, IndustryKind.CoalMine, IndustryKind.PowerPlant,
            IndustryKind.LumberCamp, IndustryKind.Sawmill, IndustryKind.Farm, IndustryKind.FoodPlant, IndustryKind.CoalMine,
            IndustryKind.LumberCamp, IndustryKind.Farm,
        ];
        foreach (var kind in kinds)
        {
            for (var attempt = 0; attempt < 3000; attempt++)
            {
                var x = rng.Next(2, size - Industry.Size - 2);
                var y = rng.Next(2, size - Industry.Size - 2);
                if (!w.CanPlaceIndustry(x, y, spacing: attempt < 2000 ? 8 : 5))
                    continue;
                if (kind == IndustryKind.LumberCamp && attempt < 1500 && w.CountForest(x, y, 3) < 6)
                    continue;
                w.AddIndustry(kind, x, y, w.IndustryPlace(kind, new Point(x + 1, y + 1)));
                break;
            }
        }
        w.UpdateCatchments();
        return w;
    }

    string IndustryPlace(IndustryKind kind, Point p)
    {
        var kindName = new Industry { Id = 0, Kind = kind, X = 0, Y = 0, Place = "" }.KindName;
        foreach (var t in Towns.OrderBy(t => t.Center.Manhattan(p)))
            if (!Industries.Any(i => i.Name == $"{t.Name} {kindName}"))
                return t.Name;
        return Places[(_rng.Next(Places.Length))];
    }

    bool CanPlaceIndustry(int x, int y, int spacing)
    {
        for (var dx = -2; dx < Industry.Size + 2; dx++)
        for (var dy = -2; dy < Industry.Size + 2; dy++)
        {
            int tx = x + dx, ty = y + dy;
            if (!InBounds(tx, ty))
                continue;
            var inside = dx >= 0 && dy >= 0 && dx < Industry.Size && dy < Industry.Size;
            if (inside && Terrain[tx, ty] == Sim.Terrain.Water)
                return false;
            if (Road[tx, ty] || HouseAt[tx, ty] != null)
                return false;
        }
        return Industries.All(i => i.DistanceTo(x, y) >= spacing && i.DistanceTo(x + 1, y + 1) >= spacing)
               && Towns.All(t => t.Center.Chebyshev(new Point(x, y)) >= t.Radius + 2);
    }

    int CountForest(int cx, int cy, int r) => Count(cx, cy, r, Sim.Terrain.Forest);
    int CountWater(int cx, int cy, int r) => Count(cx, cy, r, Sim.Terrain.Water);

    int Count(int cx, int cy, int r, Terrain kind)
    {
        var n = 0;
        for (var x = cx - r; x <= cx + r; x++)
        for (var y = cy - r; y <= cy + r; y++)
            if (InBounds(x, y) && Terrain[x, y] == kind)
                n++;
        return n;
    }

    public Industry AddIndustry(IndustryKind kind, int x, int y, string place)
    {
        var ind = new Industry { Id = Industries.Count, Kind = kind, X = x, Y = y, Place = place, Rate = _rng.Next(60, 101) };
        for (var dx = 0; dx < Industry.Size; dx++)
        for (var dy = 0; dy < Industry.Size; dy++)
        {
            IndustryAt[x + dx, y + dy] = ind.Id;
            Terrain[x + dx, y + dy] = Sim.Terrain.Grass;
        }
        Industries.Add(ind);
        return ind;
    }

    /// <summary>A town: a crossroads of streets at <paramref name="center"/>. Houses come from <see cref="GrowTown"/>.</summary>
    public Town AddTown(string name, Point center)
    {
        var town = new Town { Id = Towns.Count, Name = name, Center = center };
        Towns.Add(town);
        SetRoad(center);
        for (var d = 0; d < 4; d++)
        {
            var p = center;
            var length = 3 + _rng.Next(3);
            for (var i = 0; i < length; i++)
            {
                p = p.Step(d);
                if (!CanRoad(p))
                    break;
                SetRoad(p);
            }
        }
        return town;
    }

    void SetRoad(Point p)
    {
        Road[p.X, p.Y] = true;
        if (Terrain[p.X, p.Y] == Sim.Terrain.Forest)
            Terrain[p.X, p.Y] = Sim.Terrain.Grass;
    }

    bool CanRoad(Point p) => InBounds(p) && Terrain[p.X, p.Y] != Sim.Terrain.Water && HouseAt[p.X, p.Y] == null
                             && IndustryAt[p.X, p.Y] < 0 && StationAt[p.X, p.Y] < 0 && Rail[p.X, p.Y] == 0;

    /// <summary>Free for a house: dry, empty, beside a street.</summary>
    bool CanHouse(Point p) => InBounds(p) && Terrain[p.X, p.Y] != Sim.Terrain.Water && !Road[p.X, p.Y] && HouseAt[p.X, p.Y] == null
                              && IndustryAt[p.X, p.Y] < 0 && StationAt[p.X, p.Y] < 0 && Rail[p.X, p.Y] == 0
                              && Enumerable.Range(0, 4).Any(d => p.Step(d) is var n && InBounds(n) && Road[n.X, n.Y]);

    /// <summary>Adds up to <paramref name="count"/> houses, laying more street when the town runs out of plots.</summary>
    public int GrowTown(Town town, int count, bool instant = false)
    {
        var built = 0;
        for (var n = 0; n < count; n++)
        {
            if (TryBuildHouse(town, instant) || (ExtendRoad(town) && TryBuildHouse(town, instant)))
                built++;
        }
        return built;
    }

    bool TryBuildHouse(Town town, bool instant)
    {
        var r = town.Radius;
        var candidates = new List<Point>();
        for (var x = town.Center.X - r; x <= town.Center.X + r; x++)
        for (var y = town.Center.Y - r; y <= town.Center.Y + r; y++)
            if (CanHouse(new Point(x, y)))
                candidates.Add(new Point(x, y));
        if (candidates.Count == 0)
            return false;
        // Best of three random plots: towns fill in from the middle.
        var p = Enumerable.Range(0, 3).Select(_ => candidates[_rng.Next(candidates.Count)]).MinBy(c => c.Chebyshev(town.Center));
        var central = p.Chebyshev(town.Center) <= 2;
        var house = new House
        {
            Tile = p,
            TownId = town.Id,
            Floors = instant ? 1 + _rng.Next(central ? 4 : 2) : 1,
            Style = _rng.Next(4),
            Built = instant ? -100 : Time,
        };
        HouseAt[p.X, p.Y] = house;
        if (Terrain[p.X, p.Y] == Sim.Terrain.Forest)
            Terrain[p.X, p.Y] = Sim.Terrain.Grass;
        town.Houses.Add(house);
        return true;
    }

    bool ExtendRoad(Town town)
    {
        var r = town.Radius + 1;
        var roads = new List<Point>();
        for (var x = town.Center.X - r; x <= town.Center.X + r; x++)
        for (var y = town.Center.Y - r; y <= town.Center.Y + r; y++)
            if (InBounds(x, y) && Road[x, y])
                roads.Add(new Point(x, y));
        for (var attempt = 0; attempt < 20 && roads.Count > 0; attempt++)
        {
            var p = roads[_rng.Next(roads.Count)];
            var d = _rng.Next(4);
            var length = 2 + _rng.Next(3);
            var laid = 0;
            for (var i = 0; i < length; i++)
            {
                var n = p.Step(d);
                if (!CanRoad(n) || n.Chebyshev(town.Center) > town.Radius + 2)
                    break;
                SetRoad(n);
                p = n;
                laid++;
            }
            if (laid > 0)
                return true;
        }
        return false;
    }

    void UpgradeHouse(Town town)
    {
        var candidates = town.Houses.Where(h => h.Floors < 6).OrderBy(h => h.Tile.Chebyshev(town.Center) + _rng.Next(3)).Take(1).ToList();
        foreach (var h in candidates)
        {
            h.Floors++;
            h.Built = Time;
        }
    }

    /// <summary>Two-octave value noise in 0..1.</summary>
    static float[,] Noise(Random rng, int size, int cellA, int cellB)
    {
        var a = Octave(rng, size, cellA);
        var b = Octave(rng, size, cellB);
        var result = new float[size, size];
        for (var x = 0; x < size; x++)
        for (var y = 0; y < size; y++)
            result[x, y] = a[x, y] * 0.65f + b[x, y] * 0.35f;
        return result;
    }

    static float[,] Octave(Random rng, int size, int cell)
    {
        var n = size / cell + 2;
        var lattice = new float[n, n];
        for (var i = 0; i < n; i++)
        for (var j = 0; j < n; j++)
            lattice[i, j] = rng.NextSingle();
        var result = new float[size, size];
        for (var x = 0; x < size; x++)
        for (var y = 0; y < size; y++)
        {
            float fx = x / (float)cell, fy = y / (float)cell;
            int ix = (int)fx, iy = (int)fy;
            float tx = Smooth(fx - ix), ty = Smooth(fy - iy);
            var top = Lerp(lattice[ix, iy], lattice[ix + 1, iy], tx);
            var bottom = Lerp(lattice[ix, iy + 1], lattice[ix + 1, iy + 1], tx);
            result[x, y] = Lerp(top, bottom, ty);
        }
        return result;

        static float Smooth(float t) => t * t * (3 - 2 * t);
        static float Lerp(float a, float b, float t) => a + (b - a) * t;
    }

    // ---- queries -------------------------------------------------------------------------------------------------

    public bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Size && y < Size;
    public bool InBounds(Point p) => InBounds(p.X, p.Y);
    public Station? StationById(int id) => Stations.Find(s => s.Id == id);
    public Station? StationOn(Point p) => InBounds(p) && StationAt[p.X, p.Y] >= 0 ? StationById(StationAt[p.X, p.Y]) : null;
    public Industry? IndustryOn(Point p) => InBounds(p) && IndustryAt[p.X, p.Y] >= 0 ? Industries[IndustryAt[p.X, p.Y]] : null;
    public House? HouseOn(Point p) => InBounds(p) ? HouseAt[p.X, p.Y] : null;
    public Town? TownOf(House h) => Towns[h.TownId];
    public bool IsBridge(Point p) => InBounds(p) && Rail[p.X, p.Y] != 0 && Terrain[p.X, p.Y] == Sim.Terrain.Water;

    public bool Connected(Point a, Point b)
    {
        var d = Dirs.Between(a, b);
        return d >= 0 && InBounds(a) && InBounds(b) && (Rail[a.X, a.Y] & Dirs.Bit(d)) != 0 && (Rail[b.X, b.Y] & Dirs.Bit(Dirs.Opposite(d))) != 0;
    }

    /// <summary>
    /// Shortest path along track (breadth-first), both ends included, or null. With <paramref name="forTrain"/> set,
    /// track reserved by any other train counts as blocked (station tiles never do).
    /// </summary>
    public List<Point>? FindPath(Point from, Point to, int forTrain = -1)
    {
        if (!InBounds(from) || !InBounds(to))
            return null;
        if (from == to)
            return [from];
        var prev = new int[Size * Size];
        Array.Fill(prev, -1);
        var queue = new Queue<Point>();
        queue.Enqueue(from);
        prev[from.Y * Size + from.X] = from.Y * Size + from.X;
        while (queue.Count > 0)
        {
            var p = queue.Dequeue();
            if (p == to)
                break;
            for (var d = 0; d < 4; d++)
            {
                var n = p.Step(d);
                if (!Connected(p, n) || prev[n.Y * Size + n.X] >= 0)
                    continue;
                if (forTrain >= 0 && BlockedFor(n, forTrain))
                    continue;
                prev[n.Y * Size + n.X] = p.Y * Size + p.X;
                queue.Enqueue(n);
            }
        }
        if (prev[to.Y * Size + to.X] < 0)
            return null;
        var path = new List<Point>();
        for (var i = to.Y * Size + to.X; ; i = prev[i])
        {
            path.Add(new Point(i % Size, i / Size));
            if (i == from.Y * Size + from.X)
                break;
        }
        path.Reverse();
        return path;
    }

    bool BlockedFor(Point p, int trainId) => StationAt[p.X, p.Y] < 0 && ReservedBy[p.X, p.Y] != 0 && ReservedBy[p.X, p.Y] != trainId;

    /// <summary>The tiles a rail drag from a to b covers: along the longer axis first, then the other (an L).</summary>
    public static List<Point> PlanRail(Point a, Point b)
    {
        var path = new List<Point> { a };
        var p = a;
        var xFirst = Math.Abs(b.X - a.X) >= Math.Abs(b.Y - a.Y);
        for (var leg = 0; leg < 2; leg++)
        {
            if (xFirst == (leg == 0))
                while (p.X != b.X)
                    path.Add(p = new Point(p.X + Math.Sign(b.X - p.X), p.Y));
            else
                while (p.Y != b.Y)
                    path.Add(p = new Point(p.X, p.Y + Math.Sign(b.Y - p.Y)));
        }
        return path;
    }

    /// <summary>What laying track along <paramref name="path"/> would cost, or an error.</summary>
    public long RailCostFor(List<Point> path, out string? error)
    {
        error = null;
        if (path.Count < 2)
        {
            error = "DRAG TO LAY TRACK";
            return 0;
        }
        long cost = 0;
        foreach (var p in path)
        {
            if (!InBounds(p))
                error = "OFF THE MAP";
            else if (IndustryAt[p.X, p.Y] >= 0)
                error = "AN INDUSTRY IS IN THE WAY";
            else if (HouseAt[p.X, p.Y] != null)
                error = "A HOUSE IS IN THE WAY - BULLDOZE IT FIRST";
            else if (Rail[p.X, p.Y] == 0 && Terrain[p.X, p.Y] == Sim.Terrain.Water)
                cost += BridgeCost;
            else if (Terrain[p.X, p.Y] == Sim.Terrain.Forest)
                cost += ClearForestCost;
            if (error != null)
                return 0;
        }
        for (var i = 0; i + 1 < path.Count; i++)
            if (!Connected(path[i], path[i + 1]))
                cost += RailCost;
        return cost;
    }

    // ---- money ---------------------------------------------------------------------------------------------------

    void Spend(long amount)
    {
        Money -= amount;
        ExpenseThisMonth += amount;
    }

    void Earn(long amount)
    {
        Money += amount;
        IncomeThisMonth += amount;
        if (!GoalReached && Money >= Goal)
        {
            GoalReached = true;
            GoalTime = Time;
            Post($"YOU ARE A RAIL TYCOON! ${Goal:N0} REACHED IN {Year}");
        }
    }

    /// <summary>For tests and the demo: money from nowhere.</summary>
    public void Grant(long amount) => Money += amount;

    // ---- player actions ------------------------------------------------------------------------------------------

    public string? BuildRail(List<Point> path)
    {
        var cost = RailCostFor(path, out var error);
        if (error != null)
            return error;
        if (cost > Money)
            return $"NOT ENOUGH MONEY (${cost:N0})";
        foreach (var p in path)
            if (Terrain[p.X, p.Y] == Sim.Terrain.Forest)
                Terrain[p.X, p.Y] = Sim.Terrain.Grass;
        for (var i = 0; i + 1 < path.Count; i++)
        {
            var d = Dirs.Between(path[i], path[i + 1]);
            Rail[path[i].X, path[i].Y] |= (byte)Dirs.Bit(d);
            Rail[path[i + 1].X, path[i + 1].Y] |= (byte)Dirs.Bit(Dirs.Opposite(d));
        }
        Spend(cost);
        return null;
    }

    public string? BuildStation(Point p)
    {
        if (!InBounds(p))
            return "OFF THE MAP";
        var bits = Rail[p.X, p.Y];
        if (bits == 0)
            return "STATIONS GO ON TRACK";
        if (StationAt[p.X, p.Y] >= 0)
            return "THERE IS ALREADY A STATION HERE";
        if (Terrain[p.X, p.Y] == Sim.Terrain.Water)
            return "STATIONS CAN'T GO ON BRIDGES";
        int ns = Dirs.Bit(Dirs.N) | Dirs.Bit(Dirs.S), ew = Dirs.Bit(Dirs.E) | Dirs.Bit(Dirs.W);
        if ((bits & ns) != bits && (bits & ew) != bits)
            return "STATIONS NEED STRAIGHT TRACK";
        if (StationCost > Money)
            return $"NOT ENOUGH MONEY (${StationCost:N0})";

        var baseName = StationName(p);
        var name = baseName;
        for (var n = 2; Stations.Any(s => s.Name == name); n++)
            name = $"{baseName} {n}";
        var station = new Station { Id = _nextStationId++, Tile = p, Name = name };
        Stations.Add(station);
        StationAt[p.X, p.Y] = station.Id;
        ReservedBy[p.X, p.Y] = 0;
        Spend(StationCost);
        UpdateCatchment(station);
        var serves = station.Catchment.Select(i => i.KindName).ToList();
        if (station.HouseCount >= Station.HousesToAccept && station.Town != null)
            serves.Add($"{station.Town.Name} ({station.HouseCount} HOUSES)");
        Post($"{name} OPENED - SERVES {(serves.Count == 0 ? "NOTHING YET" : string.Join(", ", serves))}");
        return null;
    }

    /// <summary>Named after the town it serves, else after the nearest industry.</summary>
    string StationName(Point p)
    {
        var town = Towns.Where(t => t.Center.Chebyshev(p) <= t.Radius + Station.Radius).MinBy(t => t.Center.Chebyshev(p));
        if (town != null)
            return town.Name;
        var ind = Industries.MinBy(i => i.DistanceTo(p.X, p.Y));
        if (ind == null)
            return "CENTRAL";
        var shortKind = ind.Kind switch
        {
            IndustryKind.CoalMine => "COLLIERY",
            IndustryKind.PowerPlant => "POWER",
            IndustryKind.LumberCamp => "TIMBER",
            IndustryKind.Sawmill => "MILL",
            IndustryKind.Farm => "FIELDS",
            _ => "FOODWORKS",
        };
        return $"{ind.Place} {shortKind}"; // never the industry's own name, so their labels don't stack
    }

    public void UpdateCatchments()
    {
        foreach (var s in Stations)
            UpdateCatchment(s);
    }

    void UpdateCatchment(Station s)
    {
        s.Catchment.Clear();
        s.Catchment.AddRange(Industries.Where(i => i.DistanceTo(s.Tile.X, s.Tile.Y) <= Station.Radius));
        var houses = Towns.SelectMany(t => t.Houses).Where(h => h.Tile.Chebyshev(s.Tile) <= Station.Radius).ToList();
        s.HouseCount = houses.Count;
        s.Town = houses.GroupBy(h => h.TownId).OrderByDescending(g => g.Count()).Select(g => Towns[g.Key]).FirstOrDefault();
    }

    public string? BuyTrain(int stationA, int stationB)
    {
        var a = StationById(stationA);
        var b = StationById(stationB);
        if (a == null || b == null)
            return "PICK TWO STATIONS";
        if (a == b)
            return "PICK A DIFFERENT DESTINATION";
        if (FindPath(a.Tile, b.Tile) == null)
            return "NO TRACK CONNECTS THESE STATIONS";
        var model = BestModel;
        var price = TrainModel.All[model].Price;
        if (price > Money)
            return $"NOT ENOUGH MONEY (${price:N0})";
        Spend(price);
        var train = new Train { Id = _nextTrainId++, StationA = a.Id, StationB = b.Id, Destination = b.Id, Model = model, Timer = LoadSeconds, Path = [a.Tile] };
        train.Trail.Add((a.Tile.X + 0.5f, a.Tile.Y + 0.5f));
        TopUp(train, a, b);
        Trains.Add(train);
        Post($"{train.Info.Name} TRAIN {train.Id} RUNS {a.Name} - {b.Name}");
        return null;
    }

    public string? UpgradeTrain(Train t)
    {
        var best = BestModel;
        if (best <= t.Model)
            return "ALREADY THE NEWEST LOCOMOTIVE";
        var cost = TrainModel.All[best].Price - t.Info.Price / 2;
        if (cost > Money)
            return $"NOT ENOUGH MONEY (${cost:N0})";
        Spend(cost);
        t.Model = best;
        Post($"TRAIN {t.Id} UPGRADED TO {t.Info.Name}");
        return null;
    }

    public string? SellTrain(Train t)
    {
        ReleaseAll(t);
        Trains.Remove(t);
        Earn(t.Info.Price / 2);
        Post($"TRAIN {t.Id} SOLD FOR ${t.Info.Price / 2:N0}");
        return null;
    }

    public string? Bulldoze(Point p)
    {
        if (!InBounds(p))
            return "OFF THE MAP";
        if (StationOn(p) is { } st)
        {
            if (Trains.Any(t => t.StationA == st.Id || t.StationB == st.Id))
                return "SELL THE TRAINS USING THIS STATION FIRST";
            if (BulldozeCost > Money)
                return "NOT ENOUGH MONEY";
            Stations.Remove(st);
            StationAt[p.X, p.Y] = -1;
            Spend(BulldozeCost);
            return null;
        }
        if (HouseAt[p.X, p.Y] is { } house)
        {
            if (DemolishHouseCost > Money)
                return $"NOT ENOUGH MONEY (${DemolishHouseCost:N0})";
            Towns[house.TownId].Houses.Remove(house);
            HouseAt[p.X, p.Y] = null;
            Spend(DemolishHouseCost);
            UpdateCatchments();
            return null;
        }
        var bits = Rail[p.X, p.Y];
        if (bits == 0)
            return IndustryAt[p.X, p.Y] >= 0 ? "INDUSTRIES CAN'T BE REMOVED" : Road[p.X, p.Y] ? "STREETS BELONG TO THE TOWN" : "NOTHING TO REMOVE HERE";
        if (Trains.Any(t => t.State == TrainState.Moving && TrainOccupies(t, p)))
            return "A TRAIN IS ON THIS TRACK";
        if (BulldozeCost > Money)
            return "NOT ENOUGH MONEY";
        for (var d = 0; d < 4; d++)
        {
            if ((bits & Dirs.Bit(d)) == 0)
                continue;
            var n = p.Step(d);
            if (InBounds(n))
                Rail[n.X, n.Y] &= (byte)~Dirs.Bit(Dirs.Opposite(d));
        }
        Rail[p.X, p.Y] = 0;
        Spend(BulldozeCost);
        return null;
    }

    /// <summary>The head is on tile p or on its way into it.</summary>
    static bool TrainOccupies(Train t, Point p)
    {
        var i = Math.Clamp((int)MathF.Floor(t.Distance), 0, t.Path.Count - 1);
        return t.Path[i] == p || (i + 1 < t.Path.Count && t.Path[i + 1] == p);
    }

    // ---- simulation ----------------------------------------------------------------------------------------------

    public void Tick(float dt)
    {
        Time += dt;
        var quarter = (int)(Time / (MonthSeconds / 4));
        while (_lastQuarter < quarter)
        {
            _lastQuarter++;
            Produce();
            if (_lastQuarter % 4 == 0)
                NewMonth();
        }
        foreach (var t in Trains.ToArray())
            UpdateTrain(t, dt);
        Messages.RemoveAll(m => Time - m.Time > 14);
        Popups.RemoveAll(p => Time - p.Time > 2.5f);
    }

    /// <summary>A quarter month of output from industries and passengers from houses, to their nearest station.</summary>
    void Produce()
    {
        foreach (var ind in Industries)
        {
            if (ind.Produces is not { } cargo)
                continue;
            int amount;
            if (ind.IsPrimary)
                amount = Math.Max(0, ind.Rate / 4 + _rng.Next(-3, 4));
            else
            {
                amount = ind.InputStock; // processing: everything delivered comes out as product
                ind.InputStock = 0;
            }
            if (amount == 0)
                continue;
            ind.ProducedThisMonth += amount;
            var station = Stations.Where(s => s.Catchment.Contains(ind)).MinBy(s => ind.DistanceTo(s.Tile.X, s.Tile.Y));
            if (station == null)
                continue;
            var take = Math.Min(amount, Station.MaxWaiting - station.Waiting[(int)cargo]);
            station.Waiting[(int)cargo] += take;
            ind.TransportedThisMonth += take;
        }

        if (Stations.Count == 0)
            return;
        foreach (var town in Towns)
        foreach (var h in town.Houses)
        {
            var station = Stations.Where(s => s.Tile.Chebyshev(h.Tile) <= Station.Radius).MinBy(s => s.Tile.Chebyshev(h.Tile));
            if (station == null || station.HouseCount < Station.HousesToAccept)
                continue;
            var pax = (h.Residents + _rng.Next(10)) / 10;
            station.Waiting[(int)CargoType.Passengers] = Math.Min(Station.MaxWaiting, station.Waiting[(int)CargoType.Passengers] + pax);
        }
    }

    void NewMonth()
    {
        foreach (var ind in Industries)
        {
            // Well-served primaries sometimes grow; neglected ones sometimes shrink.
            if (ind.IsPrimary && ind.ProducedThisMonth > 0)
            {
                var served = ind.TransportedThisMonth / (float)ind.ProducedThisMonth;
                if (served > 0.6f && _rng.NextDouble() < 0.07 && ind.Rate < 300)
                {
                    ind.Rate = Math.Min(300, ind.Rate * 5 / 4);
                    Post($"{ind.Name} INCREASES PRODUCTION TO {ind.Rate} A MONTH");
                }
                else if (served == 0 && _rng.NextDouble() < 0.02 && ind.Rate > 40)
                {
                    ind.Rate = Math.Max(40, ind.Rate * 4 / 5);
                    Post($"{ind.Name} CUTS PRODUCTION TO {ind.Rate} A MONTH");
                }
            }
            ind.ProducedLastMonth = ind.ProducedThisMonth;
            ind.TransportedLastMonth = ind.TransportedThisMonth;
            ind.ProducedThisMonth = ind.TransportedThisMonth = 0;
        }

        foreach (var t in Trains)
        {
            Spend(t.Info.MonthlyCost);
            t.ProfitThisYear -= t.Info.MonthlyCost;
        }

        // Towns grow with the passengers, food and goods they get.
        foreach (var town in Towns)
        {
            var d = town.DeliveredThisMonth;
            var score = d[(int)CargoType.Passengers] / 3 + d[(int)CargoType.Food] + d[(int)CargoType.Goods] * 3 / 2;
            var houses = score >= 15 ? Math.Min(5, 1 + score / 60) : _rng.NextDouble() < 0.12 ? 1 : 0;
            var built = GrowTown(town, houses);
            for (var i = 0; i < d[(int)CargoType.Goods] / 40; i++)
                UpgradeHouse(town);
            if (built >= 2)
                Post($"{town.Name} IS BOOMING - POPULATION {town.Population:N0}");
            Array.Copy(d, town.DeliveredLastMonth, Cargo.Count);
            Array.Clear(d);
        }
        UpdateCatchments();

        History.Add((IncomeThisMonth, ExpenseThisMonth));
        if (History.Count > 36)
            History.RemoveAt(0);
        IncomeThisMonth = ExpenseThisMonth = 0;

        if (MonthIndex % 12 == 0)
        {
            foreach (var t in Trains)
            {
                t.ProfitLastYear = t.ProfitThisYear;
                t.ProfitThisYear = 0;
            }
            foreach (var ind in Industries)
                ind.DeliveredThisYear = 0;
            Post($"HAPPY NEW YEAR {Year}");
            foreach (var m in TrainModel.All.Where(m => m.Year == Year))
                Post($"NEW LOCOMOTIVE: {m.Name} - SPEED {m.MaxSpeed:0.#}, CARRIES {m.Capacity}, ${m.Price:N0}");
        }
    }

    // ---- trains --------------------------------------------------------------------------------------------------

    void UpdateTrain(Train t, float dt)
    {
        switch (t.State)
        {
            case TrainState.Loading:
            {
                t.Timer -= dt;
                if (t.Timer > 0)
                    break;
                if (t.FullLoad && t.Load < t.Capacity)
                {
                    // Keep topping up until full.
                    var here = StationById(t.Destination == t.StationA ? t.StationB : t.StationA);
                    var other = StationById(t.Destination);
                    if (here != null && other != null)
                        TopUp(t, here, other);
                    if (t.Load < t.Capacity)
                    {
                        t.Timer = 0.25f;
                        break;
                    }
                }
                Depart(t);
                break;
            }
            case TrainState.Waiting:
            case TrainState.NoRoute:
                t.Timer -= dt;
                if (t.Timer <= 0)
                    Depart(t);
                break;
            case TrainState.Moving:
            {
                var last = t.Path.Count - 1;
                var remaining = MathF.Max(0, last - t.Distance);
                var brake = MathF.Sqrt(2 * Train.Acceleration * remaining) + 0.4f;
                t.Speed = MathF.Min(MathF.Min(t.Info.MaxSpeed, t.Speed + Train.Acceleration * dt), brake);
                var before = (int)MathF.Floor(t.Distance);
                t.Distance += t.Speed * dt;
                var now = Math.Min((int)MathF.Floor(t.Distance), last);
                for (var i = before + 1; i <= now; i++)
                {
                    AddTrail(t, t.Path[i]);
                    // Entering tile i: is the track to the next tile still there? If not, find another way.
                    if (i < last && !Connected(t.Path[i], t.Path[i + 1]))
                    {
                        t.Distance = i;
                        t.Speed = 0;
                        Depart(t);
                        return;
                    }
                }
                ReleaseBehind(t);
                if (t.Distance >= last)
                {
                    t.Distance = last;
                    Arrive(t);
                }
                break;
            }
        }
    }

    static void AddTrail(Train t, Point p)
    {
        t.Trail.Add((p.X + 0.5f, p.Y + 0.5f));
        if (t.Trail.Count > 24)
            t.Trail.RemoveAt(0);
    }

    /// <summary>Sets off (or re-plans) from the current tile to the destination, reserving the whole way first.</summary>
    void Depart(Train t)
    {
        var from = t.CurrentTile;
        var dest = StationById(t.Destination);
        ReleaseAll(t);
        var path = dest == null ? null : FindPath(from, dest.Tile, t.Id);
        if (path != null)
        {
            t.Path = path;
            t.Distance = 0;
            t.State = TrainState.Moving;
            Reserve(t, path);
            return;
        }
        t.Path = [from];
        t.Distance = 0;
        t.Timer = 0.5f;
        if (dest != null && FindPath(from, dest.Tile) != null)
        {
            // There is a way, but another train holds it: wait here, keeping our own tile.
            t.State = TrainState.Waiting;
            Reserve(t, [from]);
            return;
        }
        if (t.State != TrainState.NoRoute)
            Post($"TRAIN {t.Id} CAN'T FIND A ROUTE");
        t.State = TrainState.NoRoute;
    }

    void Reserve(Train t, List<Point> path)
    {
        for (var i = 0; i < path.Count; i++)
        {
            var p = path[i];
            if (StationAt[p.X, p.Y] >= 0 || ReservedBy[p.X, p.Y] != 0)
                continue;
            ReservedBy[p.X, p.Y] = t.Id;
            t.Reserved.Add((p, i));
        }
    }

    void ReleaseAll(Train t)
    {
        foreach (var (p, _) in t.Reserved)
            if (ReservedBy[p.X, p.Y] == t.Id)
                ReservedBy[p.X, p.Y] = 0;
        t.Reserved.Clear();
    }

    /// <summary>Frees tiles the last wagon has left.</summary>
    void ReleaseBehind(Train t)
    {
        var tail = t.Info.Wagons * Train.WagonSpacing + 0.8f;
        while (t.Reserved.Count > 0 && t.Reserved[0].Index < t.Distance - tail)
        {
            var p = t.Reserved[0].Tile;
            if (ReservedBy[p.X, p.Y] == t.Id)
                ReservedBy[p.X, p.Y] = 0;
            t.Reserved.RemoveAt(0);
        }
    }

    void Arrive(Train t)
    {
        ReleaseAll(t);
        t.Speed = 0;
        var here = StationById(t.Destination)!;
        var otherId = t.Destination == t.StationA ? t.StationB : t.StationA;
        var other = StationById(otherId)!;
        var moved = 0;

        if (t.Load > 0 && t.Cargo is { } cargo && here.Accepts(cargo))
        {
            var distance = Math.Max(1, here.Tile.Manhattan(other.Tile));
            long pay = (long)t.Load * distance * Cargo.Rate(cargo);
            Earn(pay);
            t.ProfitThisYear += pay;
            t.Trips++;
            string to;
            if (Cargo.ForTowns(cargo))
            {
                var town = here.Town!;
                town.DeliveredThisMonth[(int)cargo] += t.Load;
                to = town.Name;
            }
            else
            {
                var industry = here.Catchment.First(i => i.Accepts == cargo);
                industry.DeliveredThisYear += t.Load;
                industry.LastDelivery = Time;
                if (industry.Produces != null)
                    industry.InputStock += t.Load;
                to = industry.Name;
            }
            Popups.Add((Time, here.Tile.X + 0.5f, here.Tile.Y + 0.5f, $"+${pay:N0}"));
            Post($"TRAIN {t.Id} DELIVERED {t.Load} {Cargo.Name(cargo)} TO {to}: +${pay:N0}");
            moved += t.Load;
            t.Load = 0;
            t.Cargo = null;
        }
        var before = t.Load;
        TopUp(t, here, other);
        moved += t.Load - before;
        t.Destination = otherId;
        t.State = TrainState.Loading;
        t.Timer = LoadSeconds + moved / 60f;
    }

    /// <summary>Loads cargo the other end accepts: the kind with most waiting, or more of what is already aboard.</summary>
    static void TopUp(Train t, Station here, Station other)
    {
        if (t.Load >= t.Capacity)
            return;
        if (t.Load == 0)
        {
            CargoType? best = null;
            for (var c = 0; c < Cargo.Count; c++)
                if (here.Waiting[c] > 0 && other.Accepts((CargoType)c) && (best == null || here.Waiting[c] > here.Waiting[(int)best]))
                    best = (CargoType)c;
            t.Cargo = best;
        }
        if (t.Cargo is not { } cargo)
            return;
        var take = Math.Min(t.Capacity - t.Load, here.Waiting[(int)cargo]);
        here.Waiting[(int)cargo] -= take;
        t.Load += take;
        if (t.Load == 0)
            t.Cargo = null;
    }

    public void Post(string text)
    {
        Messages.Add((Time, text));
        if (Messages.Count > 6)
            Messages.RemoveAt(0);
    }
}
