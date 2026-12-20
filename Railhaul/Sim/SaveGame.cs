namespace Railhaul.Sim;

/// <summary>Saving and loading the whole world to a small binary file (F5 / F9 in the game).</summary>
public sealed partial class World
{
    const uint Magic = 0x4C484152; // "RAHL"
    const int Version = 2;

    public void Save(string path)
    {
        var temp = path + ".tmp";
        using (var stream = File.Create(temp))
        using (var w = new BinaryWriter(stream))
            Write(w);
        File.Move(temp, path, overwrite: true); // atomic: a crash mid-save never leaves a broken file
    }

    public static World Load(string path)
    {
        using var stream = File.OpenRead(path);
        using var r = new BinaryReader(stream);
        return Read(r);
    }

    void Write(BinaryWriter w)
    {
        w.Write(Magic);
        w.Write(Version);
        w.Write(Size);
        w.Write(Seed);
        w.Write(Time);
        w.Write(Money);
        w.Write(IncomeThisMonth);
        w.Write(ExpenseThisMonth);
        w.Write(GoalReached);
        w.Write(GoalTime);
        w.Write(_nextStationId);
        w.Write(_nextTrainId);
        w.Write(_lastQuarter);

        w.Write(History.Count);
        foreach (var (income, expense) in History)
        {
            w.Write(income);
            w.Write(expense);
        }

        for (var x = 0; x < Size; x++)
        for (var y = 0; y < Size; y++)
        {
            w.Write((byte)Terrain[x, y]);
            w.Write(Rail[x, y]);
            w.Write(Road[x, y]);
            w.Write(ReservedBy[x, y]);
        }

        w.Write(Towns.Count);
        foreach (var t in Towns)
        {
            w.Write(t.Name);
            WritePoint(w, t.Center);
            WriteInts(w, t.DeliveredThisMonth);
            WriteInts(w, t.DeliveredLastMonth);
            w.Write(t.Houses.Count);
            foreach (var h in t.Houses)
            {
                WritePoint(w, h.Tile);
                w.Write(h.Floors);
                w.Write(h.Style);
                w.Write(h.Built);
            }
        }

        w.Write(Industries.Count);
        foreach (var i in Industries)
        {
            w.Write((int)i.Kind);
            w.Write(i.X);
            w.Write(i.Y);
            w.Write(i.Place);
            w.Write(i.Rate);
            w.Write(i.InputStock);
            w.Write(i.ProducedThisMonth);
            w.Write(i.TransportedThisMonth);
            w.Write(i.ProducedLastMonth);
            w.Write(i.TransportedLastMonth);
            w.Write(i.DeliveredThisYear);
            w.Write(i.LastDelivery);
        }

        w.Write(Stations.Count);
        foreach (var s in Stations)
        {
            w.Write(s.Id);
            WritePoint(w, s.Tile);
            w.Write(s.Name);
            WriteInts(w, s.Waiting);
        }

        w.Write(Trains.Count);
        foreach (var t in Trains)
        {
            w.Write(t.Id);
            w.Write(t.StationA);
            w.Write(t.StationB);
            w.Write(t.Model);
            w.Write(t.Destination);
            w.Write((int)t.State);
            w.Write(t.Timer);
            w.Write(t.Speed);
            w.Write(t.FullLoad);
            w.Write(t.Path.Count);
            foreach (var p in t.Path)
                WritePoint(w, p);
            w.Write(t.Distance);
            w.Write(t.Reserved.Count);
            foreach (var (p, index) in t.Reserved)
            {
                WritePoint(w, p);
                w.Write(index);
            }
            w.Write(t.Trail.Count);
            foreach (var (x, y) in t.Trail)
            {
                w.Write(x);
                w.Write(y);
            }
            w.Write(t.Cargo.HasValue ? (int)t.Cargo.Value : -1);
            w.Write(t.Load);
            w.Write(t.ProfitThisYear);
            w.Write(t.ProfitLastYear);
            w.Write(t.Trips);
        }

        w.Write(Messages.Count);
        foreach (var (time, text) in Messages)
        {
            w.Write(time);
            w.Write(text);
        }
    }

    static World Read(BinaryReader r)
    {
        if (r.ReadUInt32() != Magic)
            throw new InvalidDataException("not a Railhaul save");
        var version = r.ReadInt32();
        if (version != Version)
            throw new InvalidDataException($"save version {version} isn't supported");
        var size = r.ReadInt32();
        var seed = r.ReadInt32();
        var world = new World(size, seed);
        world.Time = r.ReadSingle();
        world.Money = r.ReadInt64();
        world.IncomeThisMonth = r.ReadInt64();
        world.ExpenseThisMonth = r.ReadInt64();
        world.GoalReached = r.ReadBoolean();
        world.GoalTime = r.ReadSingle();
        world._nextStationId = r.ReadInt32();
        world._nextTrainId = r.ReadInt32();
        world._lastQuarter = r.ReadInt32();
        world._rng = new Random(seed ^ (int)world.Time);

        var history = r.ReadInt32();
        for (var i = 0; i < history; i++)
            world.History.Add((r.ReadInt64(), r.ReadInt64()));

        for (var x = 0; x < size; x++)
        for (var y = 0; y < size; y++)
        {
            world.Terrain[x, y] = (Terrain)r.ReadByte();
            world.Rail[x, y] = r.ReadByte();
            world.Road[x, y] = r.ReadBoolean();
            world.ReservedBy[x, y] = r.ReadInt32();
        }

        var towns = r.ReadInt32();
        for (var i = 0; i < towns; i++)
        {
            var town = new Town { Id = i, Name = r.ReadString(), Center = ReadPoint(r) };
            ReadInts(r, town.DeliveredThisMonth);
            ReadInts(r, town.DeliveredLastMonth);
            var houses = r.ReadInt32();
            for (var j = 0; j < houses; j++)
            {
                var tile = ReadPoint(r);
                var floors = r.ReadInt32();
                var style = r.ReadInt32();
                var built = r.ReadSingle();
                var house = new House { Tile = tile, TownId = i, Floors = floors, Style = style, Built = built };
                town.Houses.Add(house);
                world.HouseAt[tile.X, tile.Y] = house;
            }
            world.Towns.Add(town);
        }

        var industries = r.ReadInt32();
        for (var i = 0; i < industries; i++)
        {
            var ind = new Industry
            {
                Id = i,
                Kind = (IndustryKind)r.ReadInt32(),
                X = r.ReadInt32(),
                Y = r.ReadInt32(),
                Place = r.ReadString(),
            };
            ind.Rate = r.ReadInt32();
            ind.InputStock = r.ReadInt32();
            ind.ProducedThisMonth = r.ReadInt32();
            ind.TransportedThisMonth = r.ReadInt32();
            ind.ProducedLastMonth = r.ReadInt32();
            ind.TransportedLastMonth = r.ReadInt32();
            ind.DeliveredThisYear = r.ReadInt32();
            ind.LastDelivery = r.ReadSingle();
            for (var dx = 0; dx < Industry.Size; dx++)
            for (var dy = 0; dy < Industry.Size; dy++)
                world.IndustryAt[ind.X + dx, ind.Y + dy] = ind.Id;
            world.Industries.Add(ind);
        }

        var stations = r.ReadInt32();
        for (var i = 0; i < stations; i++)
        {
            var st = new Station { Id = r.ReadInt32(), Tile = ReadPoint(r), Name = r.ReadString() };
            ReadInts(r, st.Waiting);
            world.StationAt[st.Tile.X, st.Tile.Y] = st.Id;
            world.Stations.Add(st);
        }

        var trains = r.ReadInt32();
        for (var i = 0; i < trains; i++)
        {
            var t = new Train { Id = r.ReadInt32(), StationA = r.ReadInt32(), StationB = r.ReadInt32() };
            t.Model = r.ReadInt32();
            t.Destination = r.ReadInt32();
            t.State = (TrainState)r.ReadInt32();
            t.Timer = r.ReadSingle();
            t.Speed = r.ReadSingle();
            t.FullLoad = r.ReadBoolean();
            var path = r.ReadInt32();
            var points = new List<Point>(path);
            for (var j = 0; j < path; j++)
                points.Add(ReadPoint(r));
            t.Path = points;
            t.Distance = r.ReadSingle();
            var reserved = r.ReadInt32();
            for (var j = 0; j < reserved; j++)
                t.Reserved.Add((ReadPoint(r), r.ReadInt32()));
            var trail = r.ReadInt32();
            for (var j = 0; j < trail; j++)
                t.Trail.Add((r.ReadSingle(), r.ReadSingle()));
            var cargo = r.ReadInt32();
            t.Cargo = cargo < 0 ? null : (CargoType)cargo;
            t.Load = r.ReadInt32();
            t.ProfitThisYear = r.ReadInt64();
            t.ProfitLastYear = r.ReadInt64();
            t.Trips = r.ReadInt32();
            world.Trains.Add(t);
        }

        var messages = r.ReadInt32();
        for (var i = 0; i < messages; i++)
            world.Messages.Add((r.ReadSingle(), r.ReadString()));

        world.UpdateCatchments();
        return world;
    }

    static void WritePoint(BinaryWriter w, Point p)
    {
        w.Write(p.X);
        w.Write(p.Y);
    }

    static Point ReadPoint(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32());

    static void WriteInts(BinaryWriter w, int[] values)
    {
        w.Write(values.Length);
        foreach (var v in values)
            w.Write(v);
    }

    static void ReadInts(BinaryReader r, int[] into)
    {
        var n = r.ReadInt32();
        for (var i = 0; i < n; i++)
        {
            var v = r.ReadInt32();
            if (i < into.Length)
                into[i] = v;
        }
    }
}
