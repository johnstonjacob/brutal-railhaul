using Brutal.Numerics;
using Railhaul.Sim;

namespace Railhaul;

/// <summary>
/// The 3D world, rebuilt every frame into <see cref="_scene"/>: terrain, water, roads, towns, track, bridges,
/// stations, industries, trains, particles (steam, smoke, confetti) and the tool overlays.
/// Everything is boxes and quads; emissive surfaces (windows, lamps, headlights) glow at night.
/// Members are prefixed "Scene" so they can't clash with Hud.cs.
/// </summary>
public sealed partial class Game
{
    // ---- palette -------------------------------------------------------------------------------------------------
    static readonly float3 SceneDark = new(0.14f, 0.14f, 0.15f);
    static readonly float3 SceneWarmLight = new(1.0f, 0.80f, 0.45f);
    static readonly float3 SceneGlass = new(0.30f, 0.36f, 0.45f);
    static readonly float3 SceneHeadlight = new(1.0f, 0.96f, 0.80f);

    static readonly float3[] SceneTrainColors =
    [
        new(0.80f, 0.20f, 0.15f), new(0.15f, 0.40f, 0.75f), new(0.20f, 0.55f, 0.25f), new(0.85f, 0.60f, 0.10f),
        new(0.50f, 0.25f, 0.60f), new(0.10f, 0.55f, 0.55f),
    ];

    /// <summary>One colour per cargo, shared with the HUD.</summary>
    static float3 CargoColor(CargoType c) => c switch
    {
        CargoType.Coal => new float3(0.12f, 0.12f, 0.13f),
        CargoType.Wood => new float3(0.55f, 0.36f, 0.20f),
        CargoType.Grain => new float3(0.92f, 0.78f, 0.30f),
        CargoType.Goods => new float3(0.75f, 0.28f, 0.20f),
        CargoType.Food => new float3(0.40f, 0.75f, 0.45f),
        _ => new float3(0.35f, 0.55f, 0.95f),
    };

    // ---- particles -----------------------------------------------------------------------------------------------
    struct SceneParticle
    {
        public float3 Pos, Vel, Color;
        public float Age, Life, Size, Seed;
        public bool Confetti;
    }

    const int SceneMaxParticles = 1500;
    readonly List<SceneParticle> SceneParticles = [];
    readonly Dictionary<object, float> SceneEmitters = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<int, CargoType> SceneLastCargo = [];
    readonly Random SceneRng = new(5);

    partial void BuildScene(float4x4 viewProj)
    {
        _scene.Clear();
        var w = _world;
        for (var x = 0; x < w.Size; x++)
        for (var y = 0; y < w.Size; y++)
        {
            SceneGround(x, y);
            if (w.Terrain[x, y] == Terrain.Forest)
                SceneTrees(x, y);
            if (w.Road[x, y])
                SceneRoad(x, y);
            if (w.Rail[x, y] != 0)
                SceneTrack(x, y, w.Rail[x, y], w.IsBridge(new Point(x, y)));
        }
        foreach (var town in w.Towns)
            foreach (var h in town.Houses)
                SceneHouse(h);
        foreach (var ind in w.Industries)
            SceneIndustry(ind);
        foreach (var st in w.Stations)
            SceneStation(st);
        foreach (var t in w.Trains)
            SceneTrain(t);
        SceneConfetti();
        SceneUpdateParticles();
        SceneOverlays();
    }

    // ---- helpers -------------------------------------------------------------------------------------------------

    static uint SceneHash(int x, int y, int salt = 0)
    {
        var h = (uint)(x * 73856093 ^ y * 19349663 ^ salt * 83492791);
        h ^= h >> 13;
        h *= 0x5bd1e995;
        return h ^ (h >> 15);
    }

    static float SceneRand(int x, int y, int salt) => (SceneHash(x, y, salt) & 0xffff) / 65535f;

    float SceneRandom() => SceneRng.NextSingle();

    /// <summary>A vertical rectangle on one face of a box centred at (cx, cz) with half size <paramref name="half"/>.
    /// side: 0 = +X, 1 = -X, 2 = +Z, 3 = -Z. u is the offset along the face, w its half width.</summary>
    void SceneWall(float cx, float cz, float half, int side, float u, float w, float y0, float y1, float3 color, bool emissive)
    {
        const float eps = 0.004f;
        var k = emissive ? 2f : 1f;
        switch (side)
        {
            case 0:
            {
                var fx = cx + half + eps;
                _scene.Quad(new(fx, y0, cz + u - w), new(fx, y0, cz + u + w), new(fx, y1, cz + u + w), new(fx, y1, cz + u - w), new float3(1, 0, 0) * k, color);
                break;
            }
            case 1:
            {
                var fx = cx - half - eps;
                _scene.Quad(new(fx, y0, cz + u - w), new(fx, y0, cz + u + w), new(fx, y1, cz + u + w), new(fx, y1, cz + u - w), new float3(-1, 0, 0) * k, color);
                break;
            }
            case 2:
            {
                var fz = cz + half + eps;
                _scene.Quad(new(cx + u - w, y0, fz), new(cx + u + w, y0, fz), new(cx + u + w, y1, fz), new(cx + u - w, y1, fz), new float3(0, 0, 1) * k, color);
                break;
            }
            default:
            {
                var fz = cz - half - eps;
                _scene.Quad(new(cx + u - w, y0, fz), new(cx + u + w, y0, fz), new(cx + u + w, y1, fz), new(cx + u - w, y1, fz), new float3(0, 0, -1) * k, color);
                break;
            }
        }
    }

    // ---- terrain -------------------------------------------------------------------------------------------------

    void SceneGround(int x, int y)
    {
        var v = SceneRand(x, y, 1) * 0.05f;
        switch (_world.Terrain[x, y])
        {
            case Terrain.Water:
            {
                // Two travelling waves give a gentle shimmer.
                var s = MathF.Sin(_realTime * 1.3f + x * 0.7f + y * 0.45f) * 0.5f + MathF.Sin(_realTime * 0.8f - x * 0.3f + y * 0.9f) * 0.5f;
                var color = new float3(0.20f + s * 0.02f, 0.40f + v + s * 0.035f, 0.66f + s * 0.04f);
                _scene.Flat(x, y, x + 1, y + 1, -0.02f, color);
                break;
            }
            case Terrain.Forest:
                _scene.Flat(x, y, x + 1, y + 1, 0, new float3(0.30f + v, 0.50f + v, 0.24f));
                break;
            default:
                _scene.Flat(x, y, x + 1, y + 1, 0, new float3(0.45f + v, 0.66f + v, 0.32f));
                break;
        }
    }

    void SceneTrees(int x, int y)
    {
        var n = 1 + (int)(SceneHash(x, y, 2) % 2);
        for (var i = 0; i < n; i++)
        {
            float cx = x + 0.2f + SceneRand(x, y, 10 + i) * 0.6f, cz = y + 0.2f + SceneRand(x, y, 20 + i) * 0.6f;
            var h = 0.35f + SceneRand(x, y, 30 + i) * 0.4f;
            var green = new float3(0.16f, 0.40f + SceneRand(x, y, 40 + i) * 0.12f, 0.16f);
            _scene.Block(cx, cz, 0, 0.04f, 0.04f, h * 0.4f, new float3(0.40f, 0.28f, 0.16f));
            _scene.Block(cx, cz, h * 0.3f, 0.17f, 0.17f, h * 0.45f, green);
            _scene.Block(cx, cz, h * 0.75f, 0.10f, 0.10f, h * 0.25f, green * 1.08f);
        }
    }

    // ---- roads ---------------------------------------------------------------------------------------------------

    void SceneRoad(int x, int y)
    {
        var asphalt = new float3(0.27f, 0.27f, 0.29f);
        var dash = new float3(0.88f, 0.86f, 0.72f);
        float cx = x + 0.5f, cz = y + 0.5f;
        const float hw = 0.32f, ry = 0.012f;
        _scene.Flat(cx - hw, cz - hw, cx + hw, cz + hw, ry, asphalt);
        var p = new Point(x, y);
        for (var d = 0; d < 4; d++)
        {
            var n = p.Step(d);
            if (!_world.InBounds(n) || !_world.Road[n.X, n.Y])
                continue;
            float dx = Dirs.Dx[d], dz = Dirs.Dy[d];
            float ex = cx + dx * 0.5f, ez = cz + dz * 0.5f;
            _scene.Flat(MathF.Min(cx, ex) - (dz != 0 ? hw : 0), MathF.Min(cz, ez) - (dx != 0 ? hw : 0),
                MathF.Max(cx, ex) + (dz != 0 ? hw : 0), MathF.Max(cz, ez) + (dx != 0 ? hw : 0), ry, asphalt);
            // A lane dash on each arm.
            float mx = cx + dx * 0.36f, mz = cz + dz * 0.36f;
            _scene.Flat(mx - (dx != 0 ? 0.08f : 0.015f), mz - (dz != 0 ? 0.08f : 0.015f), mx + (dx != 0 ? 0.08f : 0.015f), mz + (dz != 0 ? 0.08f : 0.015f), ry + 0.002f, dash);
        }

        if (_world.Rail[x, y] != 0)
        {
            // Level crossing: striped posts on two corners.
            foreach (var (ox, oz) in new[] { (-0.42f, -0.42f), (0.42f, 0.42f) })
                for (var i = 0; i < 4; i++)
                    _scene.Block(cx + ox, cz + oz, i * 0.1f, 0.03f, 0.03f, 0.1f, i % 2 == 0 ? new float3(0.85f, 0.15f, 0.12f) : new float3(0.95f, 0.95f, 0.95f));
            _scene.Block(cx - 0.42f, cz - 0.42f, 0.4f, 0.04f, 0.04f, 0.04f, new float3(1f, 0.25f, 0.15f), emissive: true);
        }
        else if (SceneHash(x, y, 7) % 5 == 0)
        {
            // Street lamp.
            float lx = x + 0.1f, lz = y + 0.1f;
            _scene.Block(lx, lz, 0, 0.02f, 0.02f, 0.5f, new float3(0.22f, 0.22f, 0.24f));
            _scene.Block(lx, lz, 0.5f, 0.05f, 0.05f, 0.04f, SceneWarmLight, emissive: true);
        }
    }

    // ---- houses --------------------------------------------------------------------------------------------------

    void SceneHouse(House h)
    {
        // Pop-in: grow over 0.6 s (ease-out) after being built or extended.
        var age = _world.Time - h.Built;
        var t = Math.Clamp(age / 0.6f, 0, 1);
        var grow = 1 - (1 - t) * (1 - t) * (1 - t);
        float cx = h.Tile.X + 0.5f, cz = h.Tile.Y + 0.5f;
        var style = h.Style & 3;
        var half = (0.27f + style * 0.025f) * (0.6f + 0.4f * grow);
        const float floorH = 0.27f;
        var height = h.Floors * floorH * grow;
        var wall = style switch
        {
            0 => new float3(0.66f, 0.32f, 0.24f), // brick
            1 => new float3(0.88f, 0.82f, 0.68f), // cream render
            2 => new float3(0.58f, 0.64f, 0.72f), // blue-grey
            _ => new float3(0.80f, 0.64f, 0.38f), // ochre
        };
        var roof = style switch
        {
            0 => new float3(0.30f, 0.28f, 0.30f),
            1 => new float3(0.62f, 0.22f, 0.16f),
            2 => new float3(0.35f, 0.38f, 0.42f),
            _ => new float3(0.42f, 0.26f, 0.18f),
        };
        _scene.Block(cx, cz, 0, half, half, height, wall);
        if (grow < 0.99f)
            return; // windows and roof once it's up

        var flatRoof = h.Floors >= 4 || style == 2;
        if (flatRoof)
        {
            _scene.Block(cx, cz, height, half + 0.02f, half + 0.02f, 0.04f, roof);
            _scene.Block(cx + half * 0.4f, cz - half * 0.3f, height + 0.04f, 0.06f, 0.06f, 0.08f, roof * 0.8f); // roof plant
        }
        else
        {
            // A stepped "pitched" roof.
            _scene.Block(cx, cz, height, half + 0.03f, half + 0.03f, 0.06f, roof);
            _scene.Block(cx, cz, height + 0.06f, half * 0.72f, half + 0.03f, 0.07f, roof);
            _scene.Block(cx, cz, height + 0.13f, half * 0.38f, half + 0.03f, 0.06f, roof * 0.9f);
            if (style == 0)
                _scene.Block(cx + half * 0.5f, cz + half * 0.3f, height + 0.05f, 0.04f, 0.04f, 0.18f, new float3(0.50f, 0.25f, 0.20f)); // chimney
        }

        // Windows: one or two per wall per floor; about two thirds are lit after dark.
        var perSide = half > 0.3f ? 2 : 1;
        for (var f = 0; f < h.Floors; f++)
        {
            var y0 = f * floorH + 0.09f;
            for (var side = 0; side < 4; side++)
            for (var i = 0; i < perSide; i++)
            {
                if (f == 0 && side == (int)(SceneHash(h.Tile.X, h.Tile.Y, 3) % 4) && i == 0)
                {
                    SceneWall(cx, cz, half, side, 0, 0.05f, 0, 0.16f, new float3(0.30f, 0.20f, 0.14f), false); // door
                    continue;
                }
                var u = perSide == 1 ? 0 : (i == 0 ? -half * 0.45f : half * 0.45f);
                var lit = SceneHash(h.Tile.X * 7 + side, h.Tile.Y * 13 + f, i) % 3 != 0;
                SceneWall(cx, cz, half, side, u, 0.05f, y0, y0 + 0.1f, lit ? SceneWarmLight : SceneGlass, lit);
            }
        }
    }

    // ---- track ---------------------------------------------------------------------------------------------------

    void SceneTrack(int x, int y, byte bits, bool bridge)
    {
        float cx = x + 0.5f, cz = y + 0.5f;
        var ballast = bridge ? new float3(0.40f, 0.36f, 0.34f) : new float3(0.55f, 0.50f, 0.44f);
        var sleeper = new float3(0.36f, 0.26f, 0.18f);
        var steel = new float3(0.72f, 0.72f, 0.76f);
        var onRoad = _world.Road[x, y];
        if (!onRoad)
            _scene.Block(cx, cz, 0, 0.27f, 0.27f, 0.04f, ballast);
        if (bridge)
        {
            // Stone piers out of the water, girders along both sides.
            _scene.Block(cx, cz, -0.02f, 0.16f, 0.16f, 0.03f, new float3(0.62f, 0.60f, 0.56f));
        }
        for (var d = 0; d < 4; d++)
        {
            if ((bits & Dirs.Bit(d)) == 0)
                continue;
            float dx = Dirs.Dx[d], dz = Dirs.Dy[d];
            float ex = cx + dx * 0.5f, ez = cz + dz * 0.5f; // tile edge
            float minX = MathF.Min(cx, ex), maxX = MathF.Max(cx, ex), minZ = MathF.Min(cz, ez), maxZ = MathF.Max(cz, ez);
            if (!onRoad)
                _scene.Box(new(minX - (dz != 0 ? 0.27f : 0), 0, minZ - (dx != 0 ? 0.27f : 0)), new(maxX + (dz != 0 ? 0.27f : 0), 0.04f, maxZ + (dx != 0 ? 0.27f : 0)), ballast);
            if (bridge)
            {
                for (var r = -1; r <= 1; r += 2)
                {
                    float ox = dz != 0 ? r * 0.31f : 0, oz = dx != 0 ? r * 0.31f : 0;
                    var girder = new float3(0.45f, 0.30f, 0.22f);
                    _scene.Box(new(minX + ox - (dz != 0 ? 0.025f : 0), 0.04f, minZ + oz - (dx != 0 ? 0.025f : 0)),
                        new(maxX + ox + (dz != 0 ? 0.025f : 0), 0.22f, maxZ + oz + (dx != 0 ? 0.025f : 0)), girder);
                    _scene.Block(ex + ox * 1f, ez + oz * 1f, 0.04f, 0.035f, 0.035f, 0.3f, girder * 0.85f); // post at the tile edge
                }
            }
            for (var s = 0; s < 2; s++)
            {
                var f = 0.15f + s * 0.25f;
                _scene.Block(cx + dx * f, cz + dz * f, 0.04f, dx != 0 ? 0.05f : 0.24f, dz != 0 ? 0.05f : 0.24f, 0.03f, sleeper);
            }
            for (var r = -1; r <= 1; r += 2)
            {
                float ox = dz != 0 ? r * 0.14f : 0, oz = dx != 0 ? r * 0.14f : 0;
                _scene.Box(new(minX + ox - (dz != 0 ? 0.02f : 0) - (dx != 0 ? 0.16f : 0), 0.07f, minZ + oz - (dx != 0 ? 0.02f : 0) - (dz != 0 ? 0.16f : 0)),
                    new(maxX + ox + (dz != 0 ? 0.02f : 0), 0.10f, maxZ + oz + (dx != 0 ? 0.02f : 0)), steel);
            }
        }
    }

    // ---- stations ------------------------------------------------------------------------------------------------

    void SceneStation(Station st)
    {
        float cx = st.Tile.X + 0.5f, cz = st.Tile.Y + 0.5f;
        var alongZ = (_world.Rail[st.Tile.X, st.Tile.Y] & (Dirs.Bit(Dirs.N) | Dirs.Bit(Dirs.S))) != 0;
        var platform = new float3(0.80f, 0.76f, 0.66f);
        var roof = new float3(0.62f, 0.20f, 0.16f);
        var post = new float3(0.30f, 0.30f, 0.32f);
        // Local helper: (a, c) = offsets along / across the track.
        void B(float a, float c, float y0, float ha, float hc, float h, float3 col, bool em = false) =>
            _scene.Block(alongZ ? cx + c : cx + a, alongZ ? cz + a : cz + c, y0, alongZ ? hc : ha, alongZ ? ha : hc, h, col, em);

        B(0, 0.38f, 0, 0.48f, 0.12f, 0.14f, platform);
        B(0, -0.38f, 0, 0.48f, 0.12f, 0.14f, platform);
        foreach (var a in new[] { -0.35f, 0.35f })
        {
            B(a, 0.42f, 0.14f, 0.03f, 0.03f, 0.45f, post);
            B(a, -0.42f, 0.14f, 0.03f, 0.03f, 0.45f, post);
            B(a, 0.36f, 0.5f, 0.03f, 0.03f, 0.03f, SceneWarmLight, true); // lamps under the canopy
            B(a, -0.36f, 0.5f, 0.03f, 0.03f, 0.03f, SceneWarmLight, true);
        }
        B(0, 0, 0.59f, 0.52f, 0.46f, 0.06f, roof);
        B(0, 0, 0.65f, 0.40f, 0.30f, 0.04f, roof * 0.85f);

        // Waiting cargo: a crate (or a little group of people) per 40 units, on both platforms.
        var slot = 0;
        for (var c = 0; c < Cargo.Count && slot < 12; c++)
        {
            for (var n = 0; n < st.Waiting[c] / 40 && slot < 12; n++, slot++)
            {
                var a = -0.38f + (slot % 6) * 0.15f;
                var side = slot < 6 ? 0.38f : -0.38f;
                if ((CargoType)c == CargoType.Passengers)
                {
                    B(a - 0.03f, side, 0.14f, 0.015f, 0.015f, 0.12f, CargoColor(CargoType.Passengers));
                    B(a + 0.03f, side + 0.03f, 0.14f, 0.015f, 0.015f, 0.10f, new float3(0.80f, 0.40f, 0.35f));
                }
                else
                    B(a, side, 0.14f, 0.05f, 0.05f, 0.1f, CargoColor((CargoType)c));
            }
        }
    }

    // ---- industries ----------------------------------------------------------------------------------------------

    void SceneIndustry(Industry ind)
    {
        float x = ind.X, z = ind.Y, cx = x + 1, cz = z + 1;
        var pad = new float3(0.58f, 0.55f, 0.50f);
        var busy = ind.InputStock > 0 || _world.Time - ind.LastDelivery < 15;
        switch (ind.Kind)
        {
            case IndustryKind.CoalMine:
            {
                var iron = new float3(0.45f, 0.20f, 0.15f);
                _scene.Block(cx, cz, 0, 0.95f, 0.95f, 0.03f, new float3(0.35f, 0.33f, 0.30f));
                _scene.Block(x + 0.55f, z + 0.5f, 0, 0.06f, 0.06f, 1.6f, iron);
                _scene.Block(x + 0.95f, z + 0.5f, 0, 0.06f, 0.06f, 1.6f, iron);
                _scene.Block(x + 0.75f, z + 0.5f, 1.5f, 0.28f, 0.08f, 0.1f, iron);
                _scene.Block(x + 0.75f, z + 0.5f, 1.6f, 0.18f, 0.03f, 0.36f, new float3(0.25f, 0.25f, 0.27f)); // winding wheel
                _scene.Block(x + 0.75f, z + 0.5f, 1.98f, 0.04f, 0.04f, 0.04f, new float3(1f, 0.3f, 0.2f), emissive: true); // beacon
                _scene.Block(x + 0.75f, z + 1.2f, 0, 0.35f, 0.3f, 0.45f, new float3(0.62f, 0.58f, 0.52f));
                for (var i = 0; i < 2; i++)
                    SceneWall(x + 0.75f, z + 1.2f, 0.3f, 2, -0.15f + i * 0.3f, 0.06f, 0.2f, 0.32f, SceneWarmLight, true);
                for (var i = 0; i < 3; i++) // spoil heap
                    _scene.Block(x + 1.5f, z + 1.4f, i * 0.15f, 0.42f - i * 0.12f, 0.42f - i * 0.12f, 0.15f, new float3(0.10f, 0.10f, 0.11f));
                break;
            }
            case IndustryKind.PowerPlant:
            {
                _scene.Block(cx, cz, 0, 0.95f, 0.95f, 0.03f, pad);
                _scene.Block(cx - 0.2f, cz + 0.2f, 0, 0.6f, 0.5f, 0.8f, new float3(0.70f, 0.68f, 0.64f));
                _scene.Block(cx - 0.2f, cz + 0.2f, 0.8f, 0.62f, 0.52f, 0.06f, new float3(0.35f, 0.35f, 0.38f));
                for (var i = 0; i < 4; i++)
                {
                    SceneWall(cx - 0.2f, cz + 0.2f, 0.5f, 2, -0.45f + i * 0.3f, 0.08f, 0.45f, 0.65f, SceneWarmLight, true);
                    SceneWall(cx - 0.2f, cz + 0.2f, 0.6f, 1, -0.3f + i * 0.2f, 0.06f, 0.45f, 0.65f, SceneWarmLight, true);
                }
                foreach (var ox in new[] { 0.05f, 0.35f })
                {
                    for (var i = 0; i < 4; i++)
                        _scene.Block(cx + ox, cz - 0.55f, i * 0.55f, 0.1f, 0.1f, 0.55f, i % 2 == 0 ? new float3(0.85f, 0.85f, 0.85f) : new float3(0.75f, 0.18f, 0.14f));
                    _scene.Block(cx + ox, cz - 0.55f, 2.2f, 0.04f, 0.04f, 0.04f, new float3(1f, 0.25f, 0.15f), emissive: true); // aircraft warning light
                    if (_world.Time - ind.LastDelivery < 20)
                        SceneEmit((ind, ox), 3f, new float3(cx + ox, 2.25f, cz - 0.55f), new float3(0.36f, 0.36f, 0.38f), 0.09f);
                }
                // Coal stockpile grows with recent deliveries.
                if (_world.Time - ind.LastDelivery < 40)
                    _scene.Block(cx + 0.55f, cz + 0.55f, 0, 0.3f, 0.3f, 0.12f, CargoColor(CargoType.Coal));
                break;
            }
            case IndustryKind.LumberCamp:
            {
                _scene.Block(cx, cz, 0, 0.95f, 0.95f, 0.02f, new float3(0.48f, 0.40f, 0.28f));
                _scene.Block(x + 0.5f, z + 0.5f, 0, 0.32f, 0.26f, 0.4f, new float3(0.30f, 0.45f, 0.28f));
                _scene.Block(x + 0.5f, z + 0.5f, 0.4f, 0.36f, 0.30f, 0.06f, new float3(0.40f, 0.20f, 0.14f));
                SceneWall(x + 0.5f, z + 0.5f, 0.26f, 2, 0, 0.07f, 0.18f, 0.3f, SceneWarmLight, true);
                for (var row = 0; row < 3; row++) // log pile
                    for (var i = 0; i < 4 - row; i++)
                        _scene.Block(x + 1.4f, z + 0.9f + i * 0.17f + row * 0.085f, row * 0.14f, 0.45f, 0.07f, 0.14f, CargoColor(CargoType.Wood));
                break;
            }
            case IndustryKind.Sawmill:
            {
                _scene.Block(cx, cz, 0, 0.95f, 0.95f, 0.03f, pad);
                _scene.Block(cx, cz - 0.3f, 0, 0.85f, 0.4f, 0.55f, new float3(0.62f, 0.45f, 0.28f));
                _scene.Block(cx, cz - 0.3f, 0.55f, 0.88f, 0.3f, 0.12f, new float3(0.32f, 0.22f, 0.18f));
                for (var i = 0; i < 4; i++)
                    SceneWall(cx, cz - 0.3f, 0.4f, 2, -0.6f + i * 0.4f, 0.08f, 0.25f, 0.42f, busy ? SceneWarmLight : SceneGlass, busy);
                _scene.Block(x + 1.75f, z + 0.35f, 0, 0.07f, 0.07f, 1.0f, new float3(0.45f, 0.42f, 0.40f)); // stack
                if (busy)
                    SceneEmit(ind, 2f, new float3(x + 1.75f, 1.05f, z + 0.35f), new float3(0.55f, 0.55f, 0.56f), 0.07f);
                var stacks = busy ? 4 : 2;
                for (var i = 0; i < stacks; i++) // plank stacks
                    _scene.Block(x + 0.4f + i * 0.4f, z + 1.55f, 0, 0.15f, 0.25f, 0.12f + (i % 2) * 0.1f, new float3(0.86f, 0.72f, 0.48f));
                if (busy) // finished goods waiting to go
                    _scene.Block(x + 1.7f, z + 1.6f, 0, 0.12f, 0.12f, 0.2f, CargoColor(CargoType.Goods));
                break;
            }
            case IndustryKind.Farm:
            {
                for (var i = 0; i < 6; i++)
                    _scene.Flat(x + i / 3f, z, x + (i + 1) / 3f, z + 2, 0.01f, i % 2 == 0 ? new float3(0.88f, 0.76f, 0.32f) : new float3(0.66f, 0.70f, 0.30f));
                _scene.Block(x + 0.5f, z + 0.5f, 0, 0.3f, 0.22f, 0.4f, new float3(0.70f, 0.16f, 0.12f));
                _scene.Block(x + 0.5f, z + 0.5f, 0.4f, 0.32f, 0.12f, 0.14f, new float3(0.30f, 0.26f, 0.24f));
                SceneWall(x + 0.5f, z + 0.5f, 0.22f, 2, 0, 0.08f, 0.0f, 0.25f, new float3(0.35f, 0.18f, 0.12f), false);
                _scene.Block(x + 0.95f, z + 0.45f, 0, 0.11f, 0.11f, 0.75f, new float3(0.78f, 0.78f, 0.74f)); // silo
                _scene.Block(x + 0.95f, z + 0.45f, 0.75f, 0.08f, 0.08f, 0.06f, new float3(0.55f, 0.55f, 0.58f));
                _scene.Block(x + 0.18f, z + 0.18f, 0, 0.02f, 0.02f, 0.4f, new float3(0.3f, 0.25f, 0.2f));
                _scene.Block(x + 0.18f, z + 0.18f, 0.4f, 0.04f, 0.04f, 0.04f, SceneWarmLight, emissive: true); // yard lamp
                break;
            }
            case IndustryKind.FoodPlant:
            {
                _scene.Block(cx, cz, 0, 0.95f, 0.95f, 0.03f, pad);
                _scene.Block(cx - 0.25f, cz, 0, 0.55f, 0.75f, 0.6f, new float3(0.90f, 0.90f, 0.86f));
                _scene.Block(cx - 0.25f, cz, 0.6f, 0.57f, 0.77f, 0.05f, new float3(0.22f, 0.42f, 0.70f));
                for (var i = 0; i < 4; i++)
                {
                    SceneWall(cx - 0.25f, cz, 0.55f, 0, -0.5f + i * 0.33f, 0.08f, 0.3f, 0.45f, busy ? SceneWarmLight : SceneGlass, busy);
                    SceneWall(cx - 0.25f, cz, 0.55f, 1, -0.5f + i * 0.33f, 0.08f, 0.3f, 0.45f, busy ? SceneWarmLight : SceneGlass, busy);
                }
                for (var i = 0; i < 2; i++)
                    _scene.Block(cx + 0.6f, cz - 0.4f + i * 0.6f, 0, 0.18f, 0.18f, 1.1f, new float3(0.80f, 0.80f, 0.78f));
                _scene.Block(cx - 0.6f, cz + 0.6f, 0.6f, 0.06f, 0.06f, 0.5f, new float3(0.55f, 0.55f, 0.58f)); // vent stack
                if (busy)
                {
                    SceneEmit(ind, 2f, new float3(cx - 0.6f, 1.12f, cz + 0.6f), new float3(0.92f, 0.92f, 0.94f), 0.07f);
                    _scene.Block(cx + 0.6f, cz + 0.7f, 0, 0.12f, 0.12f, 0.18f, CargoColor(CargoType.Food));
                }
                break;
            }
        }
    }

    // ---- trains --------------------------------------------------------------------------------------------------

    void SceneTrain(Train t)
    {
        if (t.Cargo is { } cargo)
            SceneLastCargo[t.Id] = cargo;
        CargoType? kind = SceneLastCargo.TryGetValue(t.Id, out var k) ? k : null;

        var head = t.HeadPosition;
        // Points to walk back along: the head, then the trail of tile centres it passed (newest first).
        var points = new List<(float X, float Y)> { head };
        for (var i = t.Trail.Count - 1; i >= 0; i--)
            points.Add(t.Trail[i]);
        var dir = SceneHeading(points, t);
        if (dir.X == 0 && dir.Y == 0)
            dir = (1, 0);
        var color = SceneTrainColors[t.Id % SceneTrainColors.Length];
        SceneLocomotive(t, head, dir, color);
        for (var w = 1; w <= t.Info.Wagons; w++)
        {
            var (pos, d) = SceneAlong(points, w * Train.WagonSpacing);
            if (d.X == 0 && d.Y == 0)
                d = dir;
            SceneWagon(pos, d, kind, t.Load > 0, color);
        }
    }

    /// <summary>Unit direction of travel at the head: towards the next path tile, else away from the trail.</summary>
    static (float X, float Y) SceneHeading(List<(float X, float Y)> points, Train t)
    {
        var i = Math.Clamp((int)MathF.Floor(t.Distance), 0, t.Path.Count - 1);
        if (t.State == TrainState.Moving && i + 1 < t.Path.Count)
            return (t.Path[i + 1].X - t.Path[i].X, t.Path[i + 1].Y - t.Path[i].Y);
        var (_, d) = SceneAlong(points, 0.3f);
        return d;
    }

    /// <summary>The point <paramref name="distance"/> back along the polyline, and the forward direction there.</summary>
    static ((float X, float Y) Pos, (float X, float Y) Dir) SceneAlong(List<(float X, float Y)> points, float distance)
    {
        var left = distance;
        for (var i = 0; i + 1 < points.Count; i++)
        {
            var a = points[i];
            var b = points[i + 1];
            float dx = a.X - b.X, dy = a.Y - b.Y;
            var len = MathF.Abs(dx) + MathF.Abs(dy); // segments are axis-aligned
            if (len < 1e-4f)
                continue;
            var dir = (dx / len, dy / len);
            if (left <= len)
                return ((a.X - dir.Item1 * left, a.Y - dir.Item2 * left), dir);
            left -= len;
        }
        return (points[^1], (0, 0));
    }

    /// <summary>A block in a vehicle's own frame: <paramref name="along"/> forward, <paramref name="across"/> to the left.</summary>
    void SceneCarBlock(float x, float z, (float X, float Y) d, float along, float across, float y0, float halfAlong, float halfAcross, float h, float3 color, bool emissive = false)
    {
        var alongX = MathF.Abs(d.X) > MathF.Abs(d.Y);
        float px = -d.Y, pz = d.X;
        float cx = x + d.X * along + px * across, cz = z + d.Y * along + pz * across;
        _scene.Block(cx, cz, y0, alongX ? halfAlong : halfAcross, alongX ? halfAcross : halfAlong, h, color, emissive);
    }

    void SceneLocomotive(Train t, (float X, float Y) p, (float X, float Y) d, float3 color)
    {
        float x = p.X, z = p.Y;
        var moving = t.State == TrainState.Moving && t.Speed > 0.3f;
        switch (t.Model)
        {
            case 0: // steam
            {
                SceneCarBlock(x, z, d, 0, 0, 0.10f, 0.32f, 0.15f, 0.06f, SceneDark);
                SceneCarBlock(x, z, d, 0.06f, 0, 0.16f, 0.22f, 0.11f, 0.17f, color);
                SceneCarBlock(x, z, d, 0.27f, 0, 0.16f, 0.05f, 0.12f, 0.18f, SceneDark); // smokebox
                SceneCarBlock(x, z, d, 0.22f, 0, 0.33f, 0.035f, 0.035f, 0.13f, SceneDark); // chimney
                SceneCarBlock(x, z, d, 0.02f, 0, 0.33f, 0.05f, 0.05f, 0.05f, new float3(0.80f, 0.65f, 0.25f)); // brass dome
                SceneCarBlock(x, z, d, -0.22f, 0, 0.16f, 0.10f, 0.15f, 0.30f, color * 0.8f); // cab
                SceneCarBlock(x, z, d, -0.22f, 0, 0.46f, 0.12f, 0.17f, 0.04f, SceneDark);
                SceneCarBlock(x, z, d, -0.17f, 0, 0.33f, 0.012f, 0.12f, 0.06f, SceneWarmLight, true); // firebox glow
                for (var i = -1; i <= 1; i++) // driving wheels
                {
                    SceneCarBlock(x, z, d, i * 0.12f, 0.155f, 0.04f, 0.045f, 0.01f, 0.1f, new float3(0.65f, 0.12f, 0.10f));
                    SceneCarBlock(x, z, d, i * 0.12f, -0.155f, 0.04f, 0.045f, 0.01f, 0.1f, new float3(0.65f, 0.12f, 0.10f));
                }
                SceneCarBlock(x, z, d, 0.33f, 0, 0.26f, 0.015f, 0.04f, 0.04f, SceneHeadlight, true);
                var chimney = new float3(x + d.X * 0.22f, 0.48f, z + d.Y * 0.22f);
                SceneEmit(t, moving ? 4f + t.Speed * 2f : 0.8f, chimney, new float3(0.93f, 0.93f, 0.93f), 0.07f);
                break;
            }
            case 1: // diesel
            {
                var stripe = new float3(0.95f, 0.80f, 0.20f);
                SceneCarBlock(x, z, d, 0, 0, 0.10f, 0.34f, 0.15f, 0.06f, SceneDark);
                SceneCarBlock(x, z, d, -0.08f, 0, 0.16f, 0.25f, 0.12f, 0.20f, color); // long hood
                SceneCarBlock(x, z, d, 0.23f, 0, 0.16f, 0.10f, 0.15f, 0.30f, color); // cab
                SceneCarBlock(x, z, d, -0.02f, 0, 0.24f, 0.33f, 0.155f, 0.035f, stripe); // stripe all round
                SceneCarBlock(x, z, d, 0.23f, 0, 0.37f, 0.105f, 0.155f, 0.05f, SceneGlass, false);
                SceneCarBlock(x, z, d, 0.333f, 0, 0.37f, 0.004f, 0.11f, 0.05f, SceneWarmLight, true); // windscreen
                SceneCarBlock(x, z, d, 0.23f, 0, 0.46f, 0.11f, 0.16f, 0.03f, SceneDark);
                SceneCarBlock(x, z, d, -0.12f, 0, 0.36f, 0.03f, 0.03f, 0.05f, SceneDark); // exhaust
                SceneCarBlock(x, z, d, 0.345f, 0, 0.2f, 0.01f, 0.05f, 0.035f, SceneHeadlight, true);
                if (moving)
                    SceneEmit(t, 1.5f + t.Speed * 0.3f, new float3(x - d.X * 0.12f, 0.43f, z - d.Y * 0.12f), new float3(0.24f, 0.24f, 0.26f), 0.05f);
                break;
            }
            default: // electric
            {
                var silver = new float3(0.86f, 0.87f, 0.90f);
                SceneCarBlock(x, z, d, 0, 0, 0.10f, 0.36f, 0.15f, 0.06f, SceneDark);
                SceneCarBlock(x, z, d, -0.03f, 0, 0.16f, 0.31f, 0.15f, 0.31f, color);
                SceneCarBlock(x, z, d, 0.31f, 0, 0.16f, 0.05f, 0.13f, 0.24f, color * 0.9f); // nose
                SceneCarBlock(x, z, d, 0.34f, 0, 0.16f, 0.03f, 0.10f, 0.16f, color * 0.85f);
                SceneCarBlock(x, z, d, 0.25f, 0, 0.36f, 0.04f, 0.152f, 0.07f, SceneGlass);
                SceneCarBlock(x, z, d, 0.287f, 0, 0.36f, 0.004f, 0.12f, 0.07f, SceneWarmLight, true); // windscreen
                SceneCarBlock(x, z, d, -0.03f, 0, 0.22f, 0.32f, 0.155f, 0.03f, silver); // side stripe
                SceneCarBlock(x, z, d, -0.03f, 0, 0.47f, 0.2f, 0.08f, 0.03f, new float3(0.45f, 0.45f, 0.48f)); // roof gear
                // Pantograph: two arms and a collector bar.
                SceneCarBlock(x, z, d, -0.10f, 0, 0.50f, 0.01f, 0.01f, 0.13f, SceneDark);
                SceneCarBlock(x, z, d, 0.0f, 0, 0.50f, 0.01f, 0.01f, 0.13f, SceneDark);
                SceneCarBlock(x, z, d, -0.05f, 0, 0.63f, 0.06f, 0.10f, 0.012f, SceneDark);
                SceneCarBlock(x, z, d, 0.375f, 0, 0.2f, 0.01f, 0.05f, 0.035f, SceneHeadlight, true);
                break;
            }
        }
    }

    void SceneWagon((float X, float Y) p, (float X, float Y) d, CargoType? kind, bool loaded, float3 trainColor)
    {
        float x = p.X, z = p.Y;
        SceneCarBlock(x, z, d, 0, 0, 0.10f, 0.29f, 0.15f, 0.05f, SceneDark);
        switch (kind)
        {
            case CargoType.Coal:
            case CargoType.Grain:
            case null:
            {
                var body = kind == CargoType.Grain ? new float3(0.72f, 0.66f, 0.50f) : kind == CargoType.Coal ? new float3(0.32f, 0.27f, 0.24f) : new float3(0.45f, 0.42f, 0.40f);
                SceneCarBlock(x, z, d, 0, 0, 0.15f, 0.28f, 0.14f, 0.2f, body);
                if (loaded && kind is { } c)
                {
                    SceneCarBlock(x, z, d, 0, 0, 0.35f, 0.25f, 0.11f, 0.04f, CargoColor(c));
                    SceneCarBlock(x, z, d, 0, 0, 0.39f, 0.15f, 0.07f, 0.03f, CargoColor(c) * 1.05f);
                }
                else
                    SceneCarBlock(x, z, d, 0, 0, 0.35f, 0.25f, 0.11f, 0.004f, body * 0.45f); // empty: dark inside
                break;
            }
            case CargoType.Wood:
            {
                var deck = new float3(0.42f, 0.30f, 0.20f);
                SceneCarBlock(x, z, d, 0, 0, 0.15f, 0.29f, 0.15f, 0.04f, deck);
                foreach (var a in new[] { -0.25f, 0.25f })
                foreach (var c in new[] { -0.13f, 0.13f })
                    SceneCarBlock(x, z, d, a, c, 0.19f, 0.015f, 0.015f, 0.18f, SceneDark); // stanchions
                if (loaded)
                {
                    foreach (var c in new[] { -0.075f, 0f, 0.075f })
                        SceneCarBlock(x, z, d, 0, c, 0.19f, 0.27f, 0.035f, 0.07f, CargoColor(CargoType.Wood));
                    foreach (var c in new[] { -0.037f, 0.037f })
                        SceneCarBlock(x, z, d, 0, c, 0.26f, 0.26f, 0.035f, 0.07f, CargoColor(CargoType.Wood) * 1.1f);
                }
                break;
            }
            case CargoType.Goods:
            case CargoType.Food:
            {
                var body = kind == CargoType.Goods ? new float3(0.58f, 0.24f, 0.17f) : new float3(0.88f, 0.90f, 0.92f);
                SceneCarBlock(x, z, d, 0, 0, 0.15f, 0.28f, 0.14f, 0.26f, body);
                SceneCarBlock(x, z, d, 0, 0, 0.41f, 0.29f, 0.15f, 0.02f, new float3(0.40f, 0.40f, 0.42f));
                SceneCarBlock(x, z, d, 0, 0, 0.17f, 0.07f, 0.145f, 0.21f, body * 0.75f); // sliding door
                if (kind == CargoType.Food)
                    SceneCarBlock(x, z, d, 0, 0, 0.33f, 0.285f, 0.145f, 0.03f, CargoColor(CargoType.Food)); // reefer stripe
                break;
            }
            default: // passengers
            {
                var body = float3.Lerp(trainColor, new float3(0.92f, 0.88f, 0.78f), 0.45f);
                SceneCarBlock(x, z, d, 0, 0, 0.15f, 0.28f, 0.14f, 0.26f, body);
                SceneCarBlock(x, z, d, 0, 0, 0.41f, 0.29f, 0.12f, 0.04f, new float3(0.42f, 0.42f, 0.45f));
                foreach (var a in new[] { -0.18f, 0f, 0.18f })
                foreach (var c in new[] { -0.142f, 0.142f })
                    SceneCarBlock(x, z, d, a, c, 0.27f, 0.06f, 0.004f, 0.07f, loaded ? SceneWarmLight : SceneGlass, loaded);
                break;
            }
        }
    }

    // ---- particles -----------------------------------------------------------------------------------------------

    /// <summary>Emits smoke from <paramref name="source"/> at <paramref name="rate"/> puffs per game second.</summary>
    void SceneEmit(object source, float rate, float3 at, float3 color, float size)
    {
        SceneEmitters.TryGetValue(source, out var acc);
        acc += rate * _frameDt * _speed; // nothing new while paused; more at higher speeds
        while (acc >= 1)
        {
            acc -= 1;
            if (SceneParticles.Count >= SceneMaxParticles)
                continue;
            SceneParticles.Add(new SceneParticle
            {
                Pos = at + new float3((SceneRandom() - 0.5f) * 0.05f, 0, (SceneRandom() - 0.5f) * 0.05f),
                Vel = new float3(0.22f + SceneRandom() * 0.1f, 0.55f + SceneRandom() * 0.35f, 0.08f + SceneRandom() * 0.08f),
                Color = color,
                Life = 2.2f + SceneRandom() * 1.2f,
                Size = size * (0.8f + SceneRandom() * 0.4f),
                Seed = SceneRandom() * 10,
            });
        }
        SceneEmitters[source] = acc;
    }

    void SceneConfetti()
    {
        if (!_world.GoalReached || _world.Time - _world.GoalTime >= 8)
            return;
        var count = 90f * _frameDt * Math.Max(_speed, 0);
        var target = _camera.Target;
        for (var i = 0; i < count + (SceneRandom() < count % 1 ? 1 : 0) && SceneParticles.Count < SceneMaxParticles; i++)
        {
            var hue = SceneRandom();
            SceneParticles.Add(new SceneParticle
            {
                Pos = target + new float3((SceneRandom() - 0.5f) * 14, 7 + SceneRandom() * 3, (SceneRandom() - 0.5f) * 14),
                Vel = new float3((SceneRandom() - 0.5f) * 1.5f, -0.3f, (SceneRandom() - 0.5f) * 1.5f),
                Color = hue < 0.2f ? new float3(1f, 0.25f, 0.25f) : hue < 0.4f ? new float3(1f, 0.85f, 0.2f) : hue < 0.6f ? new float3(0.3f, 0.85f, 0.4f)
                    : hue < 0.8f ? new float3(0.3f, 0.6f, 1f) : new float3(0.9f, 0.4f, 0.9f),
                Life = 5f,
                Size = 0.06f,
                Seed = SceneRandom() * 10,
                Confetti = true,
            });
        }
    }

    void SceneUpdateParticles()
    {
        var dt = _frameDt;
        for (var i = SceneParticles.Count - 1; i >= 0; i--)
        {
            var p = SceneParticles[i];
            p.Age += dt;
            if (p.Age >= p.Life || p.Pos.Y < -0.1f)
            {
                SceneParticles[i] = SceneParticles[^1];
                SceneParticles.RemoveAt(SceneParticles.Count - 1);
                continue;
            }
            if (p.Confetti)
            {
                p.Vel = new float3(p.Vel.X * (1 - dt), MathF.Max(p.Vel.Y - 2.5f * dt, -1.6f), p.Vel.Z * (1 - dt));
                p.Pos += p.Vel * dt + new float3(MathF.Sin(p.Age * 6 + p.Seed) * 0.6f * dt, 0, MathF.Cos(p.Age * 5 + p.Seed) * 0.6f * dt);
            }
            else
            {
                p.Vel = new float3(p.Vel.X, p.Vel.Y * (1 - 0.35f * dt), p.Vel.Z);
                p.Pos += p.Vel * dt;
            }
            SceneParticles[i] = p;

            var t = p.Age / p.Life;
            if (p.Confetti)
            {
                var flutter = 0.5f + 0.5f * MathF.Abs(MathF.Sin(p.Age * 9 + p.Seed));
                _scene.Block(p.Pos.X, p.Pos.Z, p.Pos.Y, p.Size, p.Size * flutter, 0.012f, p.Color);
            }
            else
            {
                var fade = t > 0.75f ? (1 - t) / 0.25f : 1;
                var s = p.Size * (1 + 2.6f * t) * fade;
                var c = float3.Lerp(p.Color, new float3(0.85f, 0.86f, 0.88f), t * 0.5f);
                _scene.Block(p.Pos.X, p.Pos.Z, p.Pos.Y - s, s, s, 2 * s, c);
            }
        }
    }

    // ---- overlays ------------------------------------------------------------------------------------------------

    /// <summary>Cursor, rail drag preview, station catchment, selection and reservation outlines.</summary>
    void SceneOverlays()
    {
        var gold = new float3(1f, 0.9f, 0.3f);
        switch (_selected)
        {
            case Station sel:
                SceneOutline(sel.Tile.X, sel.Tile.Y, 1, 1, gold);
                break;
            case Industry ind:
                SceneOutline(ind.X, ind.Y, Industry.Size, Industry.Size, gold);
                break;
            case Town town:
                foreach (var h in town.Houses)
                    SceneOutline(h.Tile.X + 0.06f, h.Tile.Y + 0.06f, 0.88f, 0.88f, new float3(0.95f, 0.95f, 0.75f));
                break;
            case Train train:
                foreach (var (tile, _) in train.Reserved)
                    _scene.Flat(tile.X + 0.38f, tile.Y + 0.38f, tile.X + 0.62f, tile.Y + 0.62f, 0.115f, new float3(0.45f, 0.85f, 0.95f));
                break;
        }
        if (_trainFrom is { } from && _world.StationById(from) is { } fromSt)
            SceneOutline(fromSt.Tile.X, fromSt.Tile.Y, 1, 1, new float3(0.3f, 1f, 0.4f));
        if (_hover is not { } p)
            return;

        if (_tool == Tool.Rail && _dragStart is { } start)
        {
            var path = World.PlanRail(start, p);
            _world.RailCostFor(path, out var error);
            var color = error == null ? new float3(0.3f, 0.95f, 0.4f) : new float3(1f, 0.3f, 0.25f);
            foreach (var t in path)
                if (_world.InBounds(t))
                    _scene.Flat(t.X + 0.3f, t.Y + 0.3f, t.X + 0.7f, t.Y + 0.7f, 0.12f, color);
        }
        if (_tool == Tool.Station)
            SceneOutline(p.X - Station.Radius, p.Y - Station.Radius, 2 * Station.Radius + 1, 2 * Station.Radius + 1, new float3(0.4f, 0.8f, 1f));
        var cursor = _tool == Tool.Bulldoze ? new float3(1f, 0.35f, 0.25f) : new float3(1f, 1f, 1f);
        SceneOutline(p.X, p.Y, 1, 1, cursor);
    }

    void SceneOutline(float x, float z, float w, float h, float3 color)
    {
        const float t = 0.05f, y = 0.13f;
        _scene.Flat(x, z, x + w, z + t, y, color);
        _scene.Flat(x, z + h - t, x + w, z + h, y, color);
        _scene.Flat(x, z, x + t, z + h, y, color);
        _scene.Flat(x + w - t, z, x + w, z + h, y, color);
    }
}
