namespace Railhaul.Sim;

public enum Terrain : byte { Grass, Water, Forest }

public enum CargoType { Coal, Wood, Grain, Goods, Food, Passengers }

public enum IndustryKind { CoalMine, PowerPlant, LumberCamp, Sawmill, Farm, FoodPlant }

public readonly record struct Point(int X, int Y)
{
    public Point Step(int dir) => new(X + Dirs.Dx[dir], Y + Dirs.Dy[dir]);
    public int Manhattan(Point o) => Math.Abs(X - o.X) + Math.Abs(Y - o.Y);
    public int Chebyshev(Point o) => Math.Max(Math.Abs(X - o.X), Math.Abs(Y - o.Y));
}

/// <summary>Four track directions. Map +X is east, +Y is south. A tile's rail is a bitmask of these.</summary>
public static class Dirs
{
    public const int N = 0, E = 1, S = 2, W = 3;
    public static readonly int[] Dx = [0, 1, 0, -1];
    public static readonly int[] Dy = [-1, 0, 1, 0];
    public static int Bit(int dir) => 1 << dir;
    public static int Opposite(int dir) => (dir + 2) & 3;

    /// <summary>Direction from a to an adjacent b, or -1.</summary>
    public static int Between(Point a, Point b)
    {
        for (var d = 0; d < 4; d++)
            if (a.X + Dx[d] == b.X && a.Y + Dy[d] == b.Y)
                return d;
        return -1;
    }
}

public static class Cargo
{
    public const int Count = 6;

    public static string Name(CargoType c) => c switch
    {
        CargoType.Coal => "COAL",
        CargoType.Wood => "WOOD",
        CargoType.Grain => "GRAIN",
        CargoType.Goods => "GOODS",
        CargoType.Food => "FOOD",
        _ => "PASSENGERS",
    };

    /// <summary>Payment per unit per tile of distance between the two stations.</summary>
    public static int Rate(CargoType c) => c switch
    {
        CargoType.Coal => 6,
        CargoType.Wood => 7,
        CargoType.Grain => 8,
        CargoType.Goods => 13,
        CargoType.Food => 11,
        _ => 9,
    };

    /// <summary>Cargo that towns take (rather than an industry).</summary>
    public static bool ForTowns(CargoType c) => c is CargoType.Goods or CargoType.Food or CargoType.Passengers;
}

public sealed class Industry
{
    public const int Size = 2;

    public required int Id { get; init; }
    public required IndustryKind Kind { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required string Place { get; init; }
    public string Name => $"{Place} {KindName}";
    public Point Center => new(X + 1, Y + 1);

    /// <summary>Mines, camps and farms produce from nothing; sawmills and food plants turn deliveries into output.</summary>
    public bool IsPrimary => Kind is IndustryKind.CoalMine or IndustryKind.LumberCamp or IndustryKind.Farm;

    public CargoType? Produces => Kind switch
    {
        IndustryKind.CoalMine => CargoType.Coal,
        IndustryKind.LumberCamp => CargoType.Wood,
        IndustryKind.Farm => CargoType.Grain,
        IndustryKind.Sawmill => CargoType.Goods,
        IndustryKind.FoodPlant => CargoType.Food,
        _ => null,
    };

    public CargoType? Accepts => Kind switch
    {
        IndustryKind.PowerPlant => CargoType.Coal,
        IndustryKind.Sawmill => CargoType.Wood,
        IndustryKind.FoodPlant => CargoType.Grain,
        _ => null,
    };

    public string KindName => Kind switch
    {
        IndustryKind.CoalMine => "COAL MINE",
        IndustryKind.PowerPlant => "POWER PLANT",
        IndustryKind.LumberCamp => "LUMBER CAMP",
        IndustryKind.Sawmill => "SAWMILL",
        IndustryKind.Farm => "FARM",
        _ => "FOOD PLANT",
    };

    /// <summary>Units a month (primary industries).</summary>
    public int Rate { get; set; } = 80;

    /// <summary>Delivered input waiting to be processed (secondary industries).</summary>
    public int InputStock { get; set; }

    public int ProducedThisMonth { get; set; }
    public int TransportedThisMonth { get; set; }
    public int ProducedLastMonth { get; set; }
    public int TransportedLastMonth { get; set; }
    public int DeliveredThisYear { get; set; }

    /// <summary>World time of the last delivery, so chimneys can smoke while the plant is busy.</summary>
    public float LastDelivery { get; set; } = -100;

    public bool Contains(int x, int y) => x >= X && x < X + Size && y >= Y && y < Y + Size;

    /// <summary>Chebyshev distance from a tile to the nearest tile of this industry.</summary>
    public int DistanceTo(int x, int y)
    {
        var dx = x < X ? X - x : x >= X + Size ? x - (X + Size - 1) : 0;
        var dy = y < Y ? Y - y : y >= Y + Size ? y - (Y + Size - 1) : 0;
        return Math.Max(dx, dy);
    }
}

public sealed class House
{
    public required Point Tile { get; init; }
    public required int TownId { get; init; }
    public int Floors { get; set; } = 1;
    public int Style { get; init; }
    /// <summary>World time it was built or last grew, for the pop-in animation.</summary>
    public float Built { get; set; }
    public int Residents => Floors * 9;
}

public sealed class Town
{
    public required int Id { get; init; }
    public required string Name { get; init; }
    public required Point Center { get; init; }
    public List<House> Houses { get; } = [];
    public int Population => Houses.Sum(h => h.Residents);
    public int Radius => 4 + Houses.Count / 6;

    public int[] DeliveredThisMonth { get; } = new int[Cargo.Count];
    public int[] DeliveredLastMonth { get; } = new int[Cargo.Count];
}

public sealed class Station
{
    /// <summary>Industries and houses within this many tiles (Chebyshev) are served by the station.</summary>
    public const int Radius = 3;
    public const int MaxWaiting = 800;
    /// <summary>A station takes town cargo once it reaches this many houses.</summary>
    public const int HousesToAccept = 3;

    public required int Id { get; init; }
    public required Point Tile { get; init; }
    public required string Name { get; init; }
    public int[] Waiting { get; } = new int[Cargo.Count];
    public List<Industry> Catchment { get; } = [];
    public int HouseCount { get; set; }
    public Town? Town { get; set; }

    public bool Accepts(CargoType c) => Cargo.ForTowns(c) ? HouseCount >= HousesToAccept : Catchment.Any(i => i.Accepts == c);
}

/// <summary>A locomotive design. Newer ones unlock as the years pass.</summary>
public sealed record TrainModel(string Name, int Year, float MaxSpeed, int Capacity, int Price, int MonthlyCost, int Wagons)
{
    public static readonly TrainModel[] All =
    [
        new("STEAM", 1950, 4f, 40, 12_000, 400, 3),
        new("DIESEL", 1962, 6.5f, 60, 24_000, 700, 4),
        new("ELECTRIC", 1976, 9.5f, 90, 40_000, 1_000, 5),
    ];
}

public enum TrainState { Loading, Moving, Waiting, NoRoute }

public sealed class Train
{
    public const float Acceleration = 3f; // tiles/s^2
    public const float WagonSpacing = 0.72f;

    public required int Id { get; init; }
    public required int StationA { get; init; }
    public required int StationB { get; init; }
    public int Model { get; set; }
    public TrainModel Info => TrainModel.All[Model];
    public int Capacity => Info.Capacity;
    public int Destination { get; set; }
    public TrainState State { get; set; } = TrainState.Loading;
    public float Timer { get; set; }
    public float Speed { get; set; }
    public bool FullLoad { get; set; }

    /// <summary>Tiles from the current start to the destination; the head is <see cref="Distance"/> tiles along it.</summary>
    public List<Point> Path { get; set; } = [];
    public float Distance { get; set; }

    /// <summary>Track tiles this train has reserved ahead (and is still on behind), with their index on the path.</summary>
    public List<(Point Tile, int Index)> Reserved { get; } = [];

    /// <summary>Tile centres the head has passed, newest last: the wagons follow this trail.</summary>
    public List<(float X, float Y)> Trail { get; } = [];

    public CargoType? Cargo { get; set; }
    public int Load { get; set; }
    public long ProfitThisYear { get; set; }
    public long ProfitLastYear { get; set; }
    public int Trips { get; set; }

    /// <summary>World position (tile units, tile centres at +0.5) of the head.</summary>
    public (float X, float Y) HeadPosition
    {
        get
        {
            if (Path.Count == 0)
                return (0, 0);
            var i = Math.Clamp((int)MathF.Floor(Distance), 0, Path.Count - 1);
            var a = Path[i];
            if (i + 1 >= Path.Count)
                return (a.X + 0.5f, a.Y + 0.5f);
            var b = Path[i + 1];
            var t = Distance - i;
            return (a.X + 0.5f + (b.X - a.X) * t, a.Y + 0.5f + (b.Y - a.Y) * t);
        }
    }

    public Point CurrentTile => Path[Math.Clamp((int)MathF.Floor(Distance), 0, Path.Count - 1)];
}
