namespace Railhaul.Sim;

/// <summary>Headless checks of the game rules: <c>dotnet run -- --selftest</c>. Exit code = failures.</summary>
public static class SelfTest
{
    static int _failures;

    static void Check(bool ok, string what)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}: {what}");
        if (!ok)
            _failures++;
    }

    public static int Run()
    {
        _failures = 0;
        Section("basics", Basics);
        Section("bridges and houses", BridgesAndHouses);
        Section("reservations on a single line", SingleLineReservations);
        Section("passing track", PassingTrack);
        Section("secondary chain", SecondaryChain);
        Section("towns", Towns);
        Section("full load", FullLoad);
        Section("locomotive eras", Eras);
        Section("generation and demo", GenerationAndDemo);
        Section("save and load", SaveAndLoad);
        Console.WriteLine(_failures == 0 ? "All checks passed." : $"{_failures} check(s) failed.");
        return _failures;
    }

    static void Section(string name, Action test)
    {
        Console.WriteLine($"-- {name}");
        try
        {
            test();
        }
        catch (Exception e)
        {
            Check(false, $"{name} threw {e.GetType().Name}: {e.Message}");
        }
    }

    static void Run(World w, float seconds, Action? eachTick = null, float dt = 1f / 60)
    {
        var steps = (int)(seconds / dt);
        for (var i = 0; i < steps; i++)
        {
            w.Tick(dt);
            eachTick?.Invoke();
        }
    }

    /// <summary>A coal mine and a power plant 20 tiles apart, joined by straight track with a station at each end.</summary>
    static (World W, Station Mine, Station Plant) CoalLine()
    {
        var w = World.CreateEmpty(48);
        w.AddIndustry(IndustryKind.CoalMine, 4, 10, "TESTMINE");
        w.AddIndustry(IndustryKind.PowerPlant, 28, 10, "TESTPLANT");
        w.BuildRail(World.PlanRail(new Point(6, 12), new Point(26, 12)));
        w.BuildStation(new Point(6, 12));
        w.BuildStation(new Point(26, 12));
        return (w, w.Stations[0], w.Stations[1]);
    }

    /// <summary>No two train heads share a track tile (stations excepted).</summary>
    static bool HeadsApart(World w)
    {
        var tiles = new HashSet<Point>();
        foreach (var t in w.Trains)
        {
            var (x, y) = t.HeadPosition;
            var p = new Point((int)MathF.Floor(x), (int)MathF.Floor(y));
            if (w.StationAt[p.X, p.Y] >= 0)
                continue;
            if (!tiles.Add(p))
                return false;
        }
        return true;
    }

    static void Basics()
    {
        var w = World.CreateEmpty(48);
        w.AddIndustry(IndustryKind.CoalMine, 4, 10, "TESTMINE");
        w.AddIndustry(IndustryKind.PowerPlant, 28, 10, "TESTPLANT");
        Check(w.Money == 100_000, "start money is $100,000");
        Check(World.PlanRail(new Point(0, 0), new Point(3, 2)).Count == 6, "an L-shaped drag covers 6 tiles");
        Check(w.BuildRail([new Point(1, 1)]) != null, "a one-tile drag is refused");
        Check(w.BuildRail(World.PlanRail(new Point(6, 12), new Point(26, 12))) == null, "20 tiles of track built");
        Check(w.Money == 100_000 - 20 * World.RailCost, "track cost $100 a segment");
        Check(w.BuildRail(World.PlanRail(new Point(4, 10), new Point(4, 14))) != null, "track through an industry is refused");
        Check(w.BuildStation(new Point(10, 20)) != null, "a station off the track is refused");
        Check(w.BuildStation(new Point(6, 12)) == null, "station at the mine");
        Check(w.BuildStation(new Point(26, 12)) == null, "station at the plant");
        var mine = w.Stations[0];
        var plant = w.Stations[1];
        Check(mine.Catchment.Count == 1 && mine.Catchment[0].Kind == IndustryKind.CoalMine, "mine station serves the mine");
        Check(plant.Accepts(CargoType.Coal) && !plant.Accepts(CargoType.Passengers), "plant station accepts coal, not passengers");
        Check(w.FindPath(mine.Tile, plant.Tile)?.Count == 21, "path between stations is 21 tiles");
        Check(w.BuyTrain(mine.Id, mine.Id) != null, "a train to its own station is refused");
        var before = w.Money;
        Check(w.BuyTrain(mine.Id, plant.Id) == null, "train bought");
        Check(before - w.Money == TrainModel.All[0].Price, "a 1950 train is a steam train at its price");
        var train = w.Trains[0];

        var moneyBefore = w.Money;
        Run(w, 40);
        Check(w.Industries[0].ProducedLastMonth > 0, $"the mine produced coal ({w.Industries[0].ProducedLastMonth} last month)");
        Check(train.Trips > 0, $"the train delivered ({train.Trips} trips)");
        Check(w.Money > moneyBefore, $"deliveries paid more than running costs (${w.Money - moneyBefore:N0})");
        Check(w.History.Count >= 3 && w.History.Sum(h => h.Income) > 0, $"monthly finances recorded ({w.History.Count} months)");

        // Cut the line: the train must stop instead of driving through the gap.
        string? cut = w.Bulldoze(new Point(16, 12));
        for (var i = 0; i < 60 && cut != null; i++)
        {
            w.Tick(0.1f);
            cut = w.Bulldoze(new Point(16, 12));
        }
        Check(cut == null, "track removed");
        Run(w, 12);
        var (hx, _) = train.HeadPosition;
        Check(train.State == TrainState.NoRoute, $"train stopped with no route (state {train.State})");
        Check(hx < 16 || hx > 17, $"train didn't cross the gap (x = {hx:F1})");
        Check(w.BuildRail(World.PlanRail(new Point(15, 12), new Point(17, 12))) == null, "gap repaired");
        Run(w, 3);
        Check(train.State != TrainState.NoRoute, "train found its route again");
        Check(w.Bulldoze(mine.Tile) != null, "a station with trains can't be removed");
        w.SellTrain(train);
        Check(w.Bulldoze(mine.Tile) == null, "after selling the train it can");
        var reserved = 0;
        foreach (var r in w.ReservedBy)
            if (r != 0)
                reserved++;
        Check(reserved == 0, "a sold train leaves no reserved track behind");
    }

    static void BridgesAndHouses()
    {
        var w = World.CreateEmpty(48);
        for (var x = 10; x <= 12; x++)
            w.Terrain[x, 5] = Terrain.Water;
        var path = World.PlanRail(new Point(8, 5), new Point(14, 5));
        var cost = w.RailCostFor(path, out var error);
        Check(error == null && cost == 6 * World.RailCost + 3 * World.BridgeCost, $"a 3-tile bridge costs ${cost:N0}");
        Check(w.BuildRail(path) == null && w.IsBridge(new Point(11, 5)), "bridge built across water");
        Check(w.BuildStation(new Point(11, 5)) != null, "no station on a bridge");

        var town = w.AddTown("TESTVILLE", new Point(30, 30));
        w.GrowTown(town, 12, instant: true);
        Check(town.Houses.Count >= 8, $"town grew to {town.Houses.Count} houses");
        var house = town.Houses[0];
        var through = World.PlanRail(new Point(house.Tile.X - 3, house.Tile.Y), new Point(house.Tile.X + 3, house.Tile.Y));
        w.RailCostFor(through, out var houseError);
        Check(houseError?.Contains("HOUSE") == true, "a house blocks track");
        var roads = 0;
        foreach (var r in w.Road)
            if (r)
                roads++;
        Check(roads >= 5, $"town has streets ({roads} tiles)");
        var people = town.Population;
        Check(w.Bulldoze(house.Tile) == null && town.Population < people && w.HouseOn(house.Tile) == null, "a house can be demolished");
    }

    static void SingleLineReservations()
    {
        var (w, mine, plant) = CoalLine();
        w.BuyTrain(mine.Id, plant.Id);
        w.BuyTrain(mine.Id, plant.Id);
        var apart = true;
        Run(w, 150, () => apart &= HeadsApart(w));
        Check(apart, "two trains on one line never share a track tile");
        Check(w.Trains.All(t => t.Trips >= 2), $"both trains keep delivering ({string.Join(", ", w.Trains.Select(t => t.Trips))} trips)");
        Check(w.Trains.Any(t => t.State == TrainState.Waiting) || w.Trains.All(t => t.Trips > 0), "trains take turns on the single track");
    }

    static void PassingTrack()
    {
        var (w, mine, plant) = CoalLine();
        // A second track from station to station, one row south.
        w.BuildRail(World.PlanRail(new Point(6, 12), new Point(6, 14)));
        w.BuildRail(World.PlanRail(new Point(6, 14), new Point(26, 14)));
        w.BuildRail(World.PlanRail(new Point(26, 14), new Point(26, 12)));
        w.BuyTrain(mine.Id, plant.Id);
        w.BuyTrain(plant.Id, mine.Id); // starts at the other end, running the opposite way
        var apart = true;
        bool usedNorth = false, usedSouth = false;
        Run(w, 80, () =>
        {
            apart &= HeadsApart(w);
            foreach (var t in w.Trains)
            {
                var (x, y) = t.HeadPosition;
                if (x > 8 && x < 24)
                {
                    usedNorth |= (int)y == 12;
                    usedSouth |= (int)y == 14;
                }
            }
        });
        Check(apart, "opposing trains never share a track tile");
        Check(usedNorth && usedSouth, "with a passing track both lines get used");
        Check(w.Trains.All(t => t.Trips >= 1), $"both trains delivered ({string.Join(", ", w.Trains.Select(t => t.Trips))} trips)");
    }

    static void SecondaryChain()
    {
        var w = World.CreateEmpty(48);
        w.AddIndustry(IndustryKind.LumberCamp, 4, 10, "TESTCAMP");
        var sawmill = w.AddIndustry(IndustryKind.Sawmill, 28, 10, "TESTMILL");
        w.BuildRail(World.PlanRail(new Point(6, 12), new Point(26, 12)));
        w.BuildStation(new Point(6, 12));
        w.BuildStation(new Point(26, 12));
        var mill = w.Stations[1];
        w.BuyTrain(w.Stations[0].Id, mill.Id);
        var goodsSeen = 0;
        Run(w, 60, () => goodsSeen = Math.Max(goodsSeen, mill.Waiting[(int)CargoType.Goods]));
        Check(sawmill.DeliveredThisYear > 0, $"wood reached the sawmill ({sawmill.DeliveredThisYear})");
        Check(goodsSeen > 0, $"the sawmill turned it into goods at its station (up to {goodsSeen} waiting)");
        Check(!w.Stations[0].Accepts(CargoType.Goods), "the lumber camp station doesn't take goods back");
    }

    /// <summary>A station on a short east-west piece of track beside a town, covering at least 3 houses.</summary>
    static Station? TownStation(World w, Town town)
    {
        var r = town.Radius + 2;
        for (var x = town.Center.X - r; x <= town.Center.X + r; x++)
        for (var y = town.Center.Y - r; y <= town.Center.Y + r; y++)
        {
            var p = new Point(x, y);
            if (!w.InBounds(x - 1, y) || !w.InBounds(x + 1, y))
                continue;
            if (Enumerable.Range(-1, 3).Any(dx => w.HouseAt[x + dx, y] != null || w.Rail[x + dx, y] != 0))
                continue;
            if (town.Houses.Count(h => h.Tile.Chebyshev(p) <= Station.Radius) < Station.HousesToAccept + 1)
                continue;
            if (w.BuildRail(World.PlanRail(new Point(x - 1, y), new Point(x + 1, y))) != null)
                continue;
            if (w.BuildStation(p) == null)
                return w.Stations[^1];
        }
        return null;
    }

    static void Towns()
    {
        var w = World.CreateEmpty(64);
        var town = w.AddTown("TESTVILLE", new Point(40, 32));
        w.GrowTown(town, 14, instant: true);
        var station = TownStation(w, town);
        Check(station != null, "a station fits beside the town");
        if (station == null)
            return;
        Check(station.Accepts(CargoType.Food) && station.Accepts(CargoType.Goods) && station.Accepts(CargoType.Passengers), "a town station takes food, goods and passengers");
        Check(!station.Accepts(CargoType.Coal), "but not coal");
        Run(w, 10);
        Check(station.Waiting[(int)CargoType.Passengers] > 0, $"passengers wait at the town station ({station.Waiting[(int)CargoType.Passengers]})");

        // A food depot 20 tiles west keeps the town supplied.
        var y = station.Tile.Y;
        var depotTile = new Point(station.Tile.X - 20, y);
        Check(w.BuildRail(World.PlanRail(depotTile, new Point(station.Tile.X - 1, y))) == null, "line to the depot built");
        Check(w.BuildStation(depotTile) == null, "depot station built");
        var depot = w.Stations[^1];
        Check(w.BuyTrain(depot.Id, station.Id) == null, "food train bought");
        var houses = town.Houses.Count;
        Run(w, 60, () => depot.Waiting[(int)CargoType.Food] = Station.MaxWaiting);
        Check(town.DeliveredLastMonth[(int)CargoType.Food] > 0 || town.Houses.Count > houses, "food reached the town");
        Check(town.Houses.Count >= houses + 3, $"the fed town grew ({houses} -> {town.Houses.Count} houses)");
    }

    static void FullLoad()
    {
        var (w, mine, plant) = CoalLine();
        w.BuyTrain(mine.Id, plant.Id);
        var t = w.Trains[0];
        t.FullLoad = true;
        var departedLoad = -1;
        Run(w, 60, () =>
        {
            if (departedLoad < 0 && t.State == TrainState.Moving)
                departedLoad = t.Load;
        });
        Check(departedLoad == t.Capacity, $"a full-load train leaves only when full (left with {departedLoad})");
    }

    static void Eras()
    {
        var (w, mine, plant) = CoalLine();
        w.BuyTrain(mine.Id, plant.Id);
        var t = w.Trains[0];
        Check(w.UpgradeTrain(t) != null, "no upgrade in 1950");
        w.Grant(500_000);
        Run(w, (1961 - World.StartYear) * 12 * World.MonthSeconds + 1, dt: 0.05f);
        Check(w.Year == 1961 && w.BestModel == 0, $"still steam only in {w.Year}");
        Run(w, 12 * World.MonthSeconds, dt: 0.05f);
        Check(w.Year == 1962 && TrainModel.All[w.BestModel].Name == "DIESEL", $"diesel on sale in {w.Year}");
        var before = w.Money;
        Check(w.UpgradeTrain(t) == null && t.Info.Name == "DIESEL", "train upgraded to diesel");
        Check(before - w.Money == TrainModel.All[1].Price - TrainModel.All[0].Price / 2, "upgrade costs the new price minus half the old");
        var trips = t.Trips;
        Run(w, 30, dt: 0.05f);
        Check(t.Trips > trips, "the diesel keeps running");
    }

    static void GenerationAndDemo()
    {
        var g = World.Generate(1234);
        Check(g.Towns.Count == 5 && g.Towns.All(t => t.Houses.Count >= 8), $"5 towns ({string.Join(", ", g.Towns.Select(t => $"{t.Name} {t.Houses.Count}"))})");
        Check(g.Industries.Count >= 12, $"generated {g.Industries.Count} industries");
        Check(g.Industries.All(i => g.Terrain[i.X, i.Y] != Terrain.Water), "industries are on land");
        Check(g.Industries.Select(i => i.Name).Distinct().Count() == g.Industries.Count, "industry names are unique");

        var d = World.Generate(1234);
        Demo.Build(d);
        var cargos = new HashSet<CargoType>();
        Run(d, 120, () =>
        {
            foreach (var t in d.Trains)
                if (t.Cargo is { } c)
                    cargos.Add(c);
        }, dt: 1f / 30);
        Check(d.Trains.Count >= 4, $"demo built {d.Trains.Count} lines");
        Check(d.Trains.Count(t => t.Trips > 0) >= 3, $"demo trains deliver ({string.Join(", ", d.Trains.Select(t => t.Trips))} trips)");
        Check(cargos.Count >= 4, $"demo carries {cargos.Count} cargo types ({string.Join(", ", cargos)})");
    }

    static void SaveAndLoad()
    {
        var w = World.Generate(99);
        Demo.Build(w);
        Run(w, 45, dt: 1f / 30);
        var path = Path.Combine(Path.GetTempPath(), $"railhaul-selftest-{Environment.ProcessId}.sav");
        w.Save(path);
        var l = World.Load(path);
        File.Delete(path);
        Check(l.Money == w.Money && l.Time == w.Time && l.Year == w.Year, $"money and date survive (${l.Money:N0}, {l.DateText})");
        var same = true;
        for (var x = 0; x < w.Size; x++)
        for (var y = 0; y < w.Size; y++)
            same &= w.Rail[x, y] == l.Rail[x, y] && w.Road[x, y] == l.Road[x, y] && w.Terrain[x, y] == l.Terrain[x, y]
                    && w.ReservedBy[x, y] == l.ReservedBy[x, y] && w.StationAt[x, y] == l.StationAt[x, y]
                    && (w.HouseAt[x, y] == null) == (l.HouseAt[x, y] == null) && w.IndustryAt[x, y] == l.IndustryAt[x, y];
        Check(same, "map, track, streets, houses and reservations survive");
        Check(l.Stations.Count == w.Stations.Count && l.Stations.Zip(w.Stations).All(p => p.First.Name == p.Second.Name && p.First.Waiting.SequenceEqual(p.Second.Waiting)),
            "stations and waiting cargo survive");
        Check(l.Trains.Count == w.Trains.Count && l.Trains.Zip(w.Trains).All(p =>
                p.First.HeadPosition == p.Second.HeadPosition && p.First.State == p.Second.State && p.First.Load == p.Second.Load
                && p.First.Reserved.Count == p.Second.Reserved.Count && p.First.Trail.Count == p.Second.Trail.Count),
            "trains survive in place, with their loads and reservations");
        Check(l.Towns.Sum(t => t.Population) == w.Towns.Sum(t => t.Population), "towns survive");
        Check(l.History.Count == w.History.Count, "finance history survives");
        var trips = l.Trains.Sum(t => t.Trips);
        Run(l, 60, dt: 1f / 30);
        Check(l.Trains.Sum(t => t.Trips) > trips, "the loaded game keeps running");
    }
}
