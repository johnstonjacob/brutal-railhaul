namespace Railhaul.Sim;

/// <summary>--demo: builds a working line for every cargo, so the map has trains running from the start.</summary>
public static class Demo
{
    public static void Build(World w)
    {
        w.Grant(250_000); // a head start, so the demo can afford all its lines
        Station? sawmillEnd = null;
        for (var c = 0; c < 3; c++)
        {
            var line = ConnectIndustries(w, (CargoType)c);
            if ((CargoType)c == CargoType.Wood && line is { } wood)
                sawmillEnd = wood.To;
        }

        // Goods: from the sawmill the wood line feeds, to the nearest town.
        if (sawmillEnd != null)
        {
            foreach (var town in w.Towns.OrderBy(t => t.Center.Manhattan(sawmillEnd.Tile)).Take(2))
                if (Connect(w, [sawmillEnd.Tile], TownTiles(w, town), reuseStart: sawmillEnd) != null)
                    break;
        }

        // Passengers: between the two closest towns.
        var pairs =
            from a in w.Towns
            from b in w.Towns
            where a.Id < b.Id
            orderby a.Center.Manhattan(b.Center)
            select (a, b);
        foreach (var (a, b) in pairs.Take(4))
            if (Connect(w, TownTiles(w, a), TownTiles(w, b), reuseStart: null) != null)
                break;
    }

    /// <summary>Joins the closest producer/consumer pair of a cargo. Returns the two stations, or null.</summary>
    static (Station From, Station To)? ConnectIndustries(World w, CargoType cargo)
    {
        var pairs =
            from p in w.Industries where p.Produces == cargo && p.IsPrimary
            from a in w.Industries where a.Accepts == cargo
            let d = Math.Abs(p.X - a.X) + Math.Abs(p.Y - a.Y)
            where d >= 10
            orderby d
            select (p, a);
        foreach (var (producer, acceptor) in pairs.Take(3))
            if (Connect(w, Around(w, producer).ToList(), Around(w, acceptor).ToList(), reuseStart: null) is { } line)
                return line;
        return null;
    }

    /// <summary>
    /// Tries station tiles at each end until an L of track between them can be built, then builds the track, the
    /// stations (or reuses <paramref name="reuseStart"/>) and a train.
    /// </summary>
    static (Station From, Station To)? Connect(World w, List<Point> starts, List<Point> ends, Station? reuseStart)
    {
        foreach (var s in starts)
        foreach (var e in ends)
        {
            if (s == e)
                continue;
            var path = World.PlanRail(s, e);
            // Keep lines separate, except at a reused station.
            if (path.Any(t => !w.InBounds(t) || (w.Rail[t.X, t.Y] != 0 && !(reuseStart != null && t == reuseStart.Tile))))
                continue;
            var cost = w.RailCostFor(path, out var error);
            var stations = reuseStart == null ? 2 : 1;
            if (error != null || cost + stations * World.StationCost + TrainModel.All[w.BestModel].Price > w.Money)
                continue;
            // A station needs straight track: keep each new station off the corner of the L.
            if ((reuseStart == null && Bends(path, 0)) || Bends(path, path.Count - 1))
                continue;
            if (w.BuildRail(path) != null) // (end tiles are never water: no stations on bridges)
                continue;
            Station from;
            if (reuseStart != null)
                from = reuseStart;
            else
            {
                if (w.BuildStation(s) != null)
                    continue;
                from = w.Stations[^1];
            }
            if (w.BuildStation(e) != null)
                continue;
            var to = w.Stations[^1];
            if (w.BuyTrain(from.Id, to.Id) != null)
                continue;
            return (from, to);
        }
        return null;
    }

    static bool Bends(List<Point> path, int i) =>
        i > 0 && i < path.Count - 1 && Dirs.Between(path[i - 1], path[i]) != Dirs.Between(path[i], path[i + 1]);

    static IEnumerable<Point> Around(World w, Industry ind)
    {
        for (var r = 1; r <= 2; r++)
        for (var x = ind.X - r; x < ind.X + Industry.Size + r; x++)
        for (var y = ind.Y - r; y < ind.Y + Industry.Size + r; y++)
            if (w.InBounds(x, y) && ind.DistanceTo(x, y) == r && Buildable(w, new Point(x, y)))
                yield return new Point(x, y);
    }

    /// <summary>Tiles at the edge of a town where a station would reach enough houses, best covered first.</summary>
    static List<Point> TownTiles(World w, Town town)
    {
        var tiles = new List<(Point P, int Houses)>();
        var r = town.Radius + 2;
        for (var x = town.Center.X - r; x <= town.Center.X + r; x++)
        for (var y = town.Center.Y - r; y <= town.Center.Y + r; y++)
        {
            var p = new Point(x, y);
            if (!w.InBounds(p) || !Buildable(w, p))
                continue;
            var houses = town.Houses.Count(h => h.Tile.Chebyshev(p) <= Station.Radius);
            if (houses >= Station.HousesToAccept + 1)
                tiles.Add((p, houses));
        }
        return tiles.OrderByDescending(t => t.Houses).Take(12).Select(t => t.P).ToList();
    }

    static bool Buildable(World w, Point p) =>
        w.IndustryAt[p.X, p.Y] < 0 && w.HouseAt[p.X, p.Y] == null && w.Terrain[p.X, p.Y] != Terrain.Water && w.StationAt[p.X, p.Y] < 0;
}
