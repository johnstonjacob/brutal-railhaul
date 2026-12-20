using System.Diagnostics;
using Brutal.GlfwApi;
using Brutal.Numerics;
using Railhaul.Gfx;
using Railhaul.Sim;

namespace Railhaul;

public enum Tool { Inspect, Rail, Station, Train, Bulldoze }

/// <summary>A clickable HUD rectangle, rebuilt every frame by the HUD code.</summary>
public readonly record struct HudButton(float X, float Y, float W, float H, Action OnClick);

/// <summary>
/// Window, main loop, input, tools, camera and lighting. The rules live in <see cref="World"/>.
/// Other parts of this partial class: Scene.cs (the 3D world, particles) and Hud.cs (all 2D overlays).
/// </summary>
public sealed partial class Game : IDisposable
{
    const float Dt = 1f / 60;
    public const string SavePath = "railhaul.sav";

    // ---- shared state (read by Scene.cs and Hud.cs) --------------------------------------------------------------
    World _world;
    readonly GlfwWindow _window;
    readonly Renderer _renderer;
    readonly MeshBatch _scene = new();
    readonly MeshBatch _hud = new();
    readonly Camera _camera;

    Tool _tool = Tool.Inspect;
    double2 _cursor; // window units, from GLFW's cursor events
    float2 _mouse; // framebuffer pixels
    Point? _hover; // map tile under the cursor (null when over the HUD or off the map)
    Point? _dragStart; // rail tool: where the drag began
    bool _panning;
    float3 _grab;
    int? _trainFrom; // train tool: first station picked
    object? _selected; // Train, Station, Industry or Town shown in the info panel
    Train? _follow; // camera follows this train
    (string Text, float Until) _toast; // error message, until _realTime
    float _realTime; // seconds since start, unaffected by pause and speed
    float _frameDt; // real seconds since the previous frame
    int _speed = 1; // 0 = paused, 1, 2 or 4
    bool _dayNight = true; // N toggles; off = permanent daylight
    bool _showFinances; // F toggles the finance window
    Renderer.Lighting _light;
    readonly HashSet<GlfwKey> _held = [];

    /// <summary>Clickable HUD areas this frame (filled by Hud.cs). Clicks inside them never reach the map.</summary>
    readonly List<HudButton> _buttons = [];

    /// <summary>Other HUD areas that block map clicks this frame (panels), filled by Hud.cs.</summary>
    readonly List<(float X, float Y, float W, float H)> _hudBlockers = [];

    public Game(World world)
    {
        _world = world;
        // Open on the biggest town: the liveliest place on a new map.
        var start = world.Towns.MaxBy(t => t.Population)?.Center ?? new Point(world.Size / 2, world.Size / 2);
        _camera = new Camera(new float3(start.X + 0.5f, 0, start.Y + 0.5f));
        if (!Glfw.Init())
            throw new InvalidOperationException("GLFW couldn't initialise");
        Glfw.WindowHint(GlfwWindowHint.ClientApi, 0);
        Glfw.WindowHint(GlfwWindowHint.Resizable, 1);
        _window = Glfw.CreateWindow(new GlfwWindow.CreateInfo { Title = "Railhaul", Size = new int2(1600, 900) });
        _window.OnKey += OnKey;
        _window.OnMouseButton += OnMouseButton;
        _window.OnScroll += (_, offset) => _camera.Zoom((float)offset.Y);
        _window.OnCursorPos += (_, pos) =>
        {
            _cursor = pos;
            UpdateMouse(); // so a click that arrives with its own move lands where it was aimed
        };
        _cursor = _window.CursorPos;
        _renderer = new Renderer(_window);
        Console.WriteLine($"GPU: {_renderer.GpuName}");
        if (world.Trains.Count == 0)
        {
            _world.Post("WELCOME TO RAILHAUL! CLICK AN INDUSTRY OR TOWN (1) TO SEE WHAT IT NEEDS.");
            _world.Post("BUILD TRACK (2), A STATION AT EACH END (3), THEN BUY A TRAIN (4).");
        }
    }

    public void Run()
    {
        var clock = Stopwatch.StartNew();
        var last = 0.0;
        var acc = 0.0;
        while (!_window.ShouldClose)
        {
            var now = clock.Elapsed.TotalSeconds;
            var frame = Math.Min(now - last, 0.1);
            last = now;
            _frameDt = (float)frame;
            _realTime += _frameDt;
            Glfw.PollEvents();
            UpdateMouse();
            UpdateCamera(_frameDt);

            acc += frame * _speed;
            var steps = 0;
            while (acc >= Dt && steps < 16)
            {
                _world.Tick(Dt);
                acc -= Dt;
                steps++;
            }
            if (steps == 16)
                acc = 0;
            DropStaleSelection();

            var size = _renderer.Size;
            _light = ComputeLighting(out var sky);
            if (size.X == 0 || size.Y == 0)
            {
                _renderer.Render(_scene, default, _hud, default, sky, _light); // waits while minimised
                continue;
            }
            var viewProj = _camera.ViewProjection(size.X / (float)size.Y);
            BuildScene(viewProj);
            BuildHud(size, viewProj);
            _renderer.Render(_scene, viewProj, _hud, float4x4.CreateOrthographicOffCenter(0, size.X, 0, size.Y, 0, 1), sky, _light);
        }
    }

    /// <summary>Implemented in Scene.cs: fills <see cref="_scene"/> with the 3D world for this frame.</summary>
    partial void BuildScene(float4x4 viewProj);

    /// <summary>Implemented in Hud.cs: fills <see cref="_hud"/>, <see cref="_buttons"/> and <see cref="_hudBlockers"/>.</summary>
    partial void BuildHud(int2 size, float4x4 viewProj);

    void DropStaleSelection()
    {
        if (_selected is Train t && !_world.Trains.Contains(t) || _selected is Station s && !_world.Stations.Contains(s))
            _selected = null;
        if (_follow != null && !_world.Trains.Contains(_follow))
            _follow = null;
    }

    // ---- lighting ------------------------------------------------------------------------------------------------

    static float Smooth(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>Sun, sky and night amount for the current time of day, and the background colour.</summary>
    Renderer.Lighting ComputeLighting(out float3 sky)
    {
        var phase = _dayNight ? _world.DayPhase : 0.42f;
        var angle = (phase - 0.25f) * 2 * MathF.PI; // 0 at sunrise, pi/2 at noon
        var height = MathF.Sin(angle);
        var sunDir = float3.Normalize(new float3(MathF.Cos(angle) * 0.8f, MathF.Max(height, 0.05f), 0.35f));
        var day = Smooth(-0.15f, 0.25f, height);
        var night = 1 - Smooth(-0.1f, 0.15f, height);
        var dusk = (1 - Smooth(0f, 0.35f, MathF.Abs(height))) * Smooth(-0.3f, 0f, height);
        var ambient = float3.Lerp(new float3(0.10f, 0.13f, 0.24f), new float3(0.58f, 0.62f, 0.72f), day) + new float3(0.25f, 0.10f, 0.02f) * dusk;
        sky = float3.Lerp(new float3(0.03f, 0.04f, 0.10f), new float3(0.55f, 0.70f, 0.86f), day) + new float3(0.35f, 0.14f, 0.02f) * dusk;
        return new Renderer.Lighting(sunDir, 0.95f * Smooth(0f, 0.25f, height), ambient, night);
    }

    // ---- input ---------------------------------------------------------------------------------------------------

    void UpdateMouse()
    {
        var size = _renderer?.Size ?? default;
        var win = _window.Size;
        // Cursor positions are in window units; the framebuffer may be larger on high-DPI screens.
        _mouse = new float2((float)_cursor.X * size.X / Math.Max(1, win.X), (float)_cursor.Y * size.Y / Math.Max(1, win.Y));
        _hover = null;
        if (size.X == 0 || size.Y == 0)
            return;
        if (_camera.Pick(_mouse, size) is not { } hit)
            return;
        if (_panning)
        {
            _camera.Target += _grab - hit;
            return;
        }
        if (OverHud())
            return;
        var p = new Point((int)MathF.Floor(hit.X), (int)MathF.Floor(hit.Z));
        if (_world.InBounds(p))
            _hover = p;
    }

    bool OverHud() => _buttons.Any(b => Inside(b.X, b.Y, b.W, b.H)) || _hudBlockers.Any(b => Inside(b.X, b.Y, b.W, b.H));

    bool Inside(float x, float y, float w, float h) => _mouse.X >= x && _mouse.X < x + w && _mouse.Y >= y && _mouse.Y < y + h;

    void UpdateCamera(float dt)
    {
        var move = float2.Zero;
        if (_held.Contains(GlfwKey.W) || _held.Contains(GlfwKey.Up)) move.Y += 1;
        if (_held.Contains(GlfwKey.S) || _held.Contains(GlfwKey.Down)) move.Y -= 1;
        if (_held.Contains(GlfwKey.D) || _held.Contains(GlfwKey.Right)) move.X += 1;
        if (_held.Contains(GlfwKey.A) || _held.Contains(GlfwKey.Left)) move.X -= 1;
        if (move.X != 0 || move.Y != 0 || _panning)
            _follow = null;
        if (_follow != null)
        {
            var (x, y) = _follow.HeadPosition;
            _camera.Target = float3.Lerp(_camera.Target, new float3(x, 0, y), MathF.Min(1, dt * 4));
        }
        _camera.Update(dt, move, _world.Size);
    }

    void OnKey(GlfwWindow window, GlfwKey key, int scancode, GlfwKeyAction action, GlfwModifier mods)
    {
        if (action == GlfwKeyAction.Release)
        {
            _held.Remove(key);
            return;
        }
        if (action != GlfwKeyAction.Press)
            return;
        _held.Add(key);
        switch (key)
        {
            case GlfwKey.Number1: SetTool(Tool.Inspect); break;
            case GlfwKey.Number2: SetTool(Tool.Rail); break;
            case GlfwKey.Number3: SetTool(Tool.Station); break;
            case GlfwKey.Number4: SetTool(Tool.Train); break;
            case GlfwKey.Number5: SetTool(Tool.Bulldoze); break;
            case GlfwKey.Q: _camera.Rotate(-1); break;
            case GlfwKey.E: _camera.Rotate(1); break;
            case GlfwKey.Space: _speed = _speed == 0 ? 1 : 0; break;
            case GlfwKey.Tab: _speed = _speed switch { 1 => 2, 2 => 4, _ => 1 }; break;
            case GlfwKey.F: _showFinances = !_showFinances; break;
            case GlfwKey.N: _dayNight = !_dayNight; break;
            case GlfwKey.F5: Save(); break;
            case GlfwKey.F9: Load(); break;
            case GlfwKey.Escape:
                _dragStart = null;
                _trainFrom = null;
                _selected = null;
                _follow = null;
                _showFinances = false;
                break;
        }
    }

    void Save()
    {
        try
        {
            _world.Save(SavePath);
            _world.Post($"GAME SAVED ({_world.DateText}) - F9 TO LOAD");
        }
        catch (Exception e)
        {
            Report($"SAVE FAILED: {e.Message}".ToUpperInvariant());
        }
    }

    void Load()
    {
        try
        {
            _world = World.Load(SavePath);
            _selected = null;
            _follow = null;
            _trainFrom = null;
            _dragStart = null;
            _world.Post($"GAME LOADED ({_world.DateText})");
        }
        catch (FileNotFoundException)
        {
            Report("NO SAVED GAME YET - F5 SAVES");
        }
        catch (Exception e)
        {
            Report($"LOAD FAILED: {e.Message}".ToUpperInvariant());
        }
    }

    void SetTool(Tool tool)
    {
        _tool = tool;
        _dragStart = null;
        _trainFrom = null;
    }

    void OnMouseButton(GlfwWindow window, GlfwMouseButton button, GlfwButtonAction action, GlfwModifier mods)
    {
        if (button is GlfwMouseButton.Number2 or GlfwMouseButton.Number3) // right or middle: drag the map
        {
            _panning = false;
            if (action == GlfwButtonAction.Press && _camera.Pick(_mouse, _renderer.Size) is { } hit)
            {
                _grab = hit;
                _panning = true;
            }
            return;
        }
        if (button != GlfwMouseButton.Number1)
            return;

        if (action == GlfwButtonAction.Release)
        {
            if (_tool == Tool.Rail && _dragStart is { } from && _hover is { } to)
                Report(_world.BuildRail(World.PlanRail(from, to)));
            _dragStart = null;
            return;
        }

        // HUD first: the last button added is drawn on top, so it wins.
        for (var i = _buttons.Count - 1; i >= 0; i--)
        {
            var b = _buttons[i];
            if (Inside(b.X, b.Y, b.W, b.H))
            {
                b.OnClick();
                return;
            }
        }
        if (OverHud() || _hover is not { } p)
            return;
        switch (_tool)
        {
            case Tool.Inspect:
                _selected = (object?)TrainAt(p) ?? (object?)_world.StationOn(p) ?? (object?)_world.IndustryOn(p)
                    ?? (_world.HouseOn(p) is { } h ? _world.TownOf(h) : TownNear(p));
                break;
            case Tool.Rail:
                _dragStart = p;
                break;
            case Tool.Station:
                Report(_world.BuildStation(p));
                break;
            case Tool.Train:
                if (_world.StationOn(p) is not { } st)
                    Report("CLICK A STATION");
                else if (_trainFrom is not { } a)
                    _trainFrom = st.Id;
                else
                {
                    var error = _world.BuyTrain(a, st.Id);
                    Report(error);
                    if (error == null)
                    {
                        _trainFrom = null;
                        _selected = _world.Trains[^1];
                    }
                }
                break;
            case Tool.Bulldoze:
                if (TrainAt(p) is { } train)
                    Report(_world.SellTrain(train));
                else
                    Report(_world.Bulldoze(p));
                break;
        }
    }

    /// <summary>A town whose streets are at this tile.</summary>
    Town? TownNear(Point p) => _world.InBounds(p) && _world.Road[p.X, p.Y]
        ? _world.Towns.MinBy(t => t.Center.Chebyshev(p))
        : null;

    Train? TrainAt(Point p) => _world.Trains
        .Select(t => (Train: t, Dist: MathF.Abs(t.HeadPosition.X - (p.X + 0.5f)) + MathF.Abs(t.HeadPosition.Y - (p.Y + 0.5f))))
        .Where(x => x.Dist < 1.2f)
        .OrderBy(x => x.Dist)
        .Select(x => x.Train)
        .FirstOrDefault();

    void Report(string? error)
    {
        if (error != null)
            _toast = (error, _realTime + 3);
    }

    public void Dispose()
    {
        _renderer?.Dispose();
        _window?.Dispose();
        Glfw.Terminate();
    }
}

/// <summary>Orbit camera over the map: pans on the ground plane, zooms, turns in 90-degree steps, and picks tiles.</summary>
public sealed class Camera(float3 target)
{
    const float Pitch = 0.95f; // radians above the horizon
    float _yaw = MathF.PI / 4, _yawTarget = MathF.PI / 4;

    public float3 Target { get; set; } = target;
    public float Distance { get; private set; } = 36;
    public float Yaw => _yaw;

    public void Zoom(float wheel) => Distance = Math.Clamp(Distance * MathF.Pow(0.88f, wheel), 6, 130);

    public void Rotate(int steps) => _yawTarget += steps * MathF.PI / 2;

    public void Update(float dt, float2 move, int mapSize)
    {
        _yaw += (_yawTarget - _yaw) * MathF.Min(1, dt * 10);
        float s = MathF.Sin(_yaw), c = MathF.Cos(_yaw);
        // Screen-up on the ground is away from the eye; screen-right is perpendicular to it.
        var forward = new float3(-s, 0, -c);
        var right = new float3(c, 0, -s);
        var speed = Distance * 0.9f * dt;
        var t = Target + (forward * move.Y + right * move.X) * speed;
        Target = new float3(Math.Clamp(t.X, 0, mapSize), 0, Math.Clamp(t.Z, 0, mapSize));
    }

    public float3 Eye => Target + new float3(MathF.Sin(_yaw) * MathF.Cos(Pitch), MathF.Sin(Pitch), MathF.Cos(_yaw) * MathF.Cos(Pitch)) * Distance;

    public float4x4 ViewProjection(float aspect)
    {
        var view = float4x4.CreateLookAt(Eye, Target, new float3(0, 1, 0));
        var proj = float4x4.CreatePerspectiveFieldOfView(35f * MathF.PI / 180f, aspect, 0.5f, 600f);
        proj.M22 = -proj.M22; // Vulkan clip space has +Y down
        return view * proj;
    }

    /// <summary>Where the ray under a framebuffer pixel meets the ground (y = 0), if it does.</summary>
    public float3? Pick(float2 pixel, int2 size)
    {
        if (size.X == 0 || size.Y == 0 || !float4x4.Invert(ViewProjection(size.X / (float)size.Y), out var inverse))
            return null;
        float nx = pixel.X / size.X * 2 - 1, ny = pixel.Y / size.Y * 2 - 1;
        var near = float4.Transform(new float4(nx, ny, 0, 1), inverse);
        var far = float4.Transform(new float4(nx, ny, 1, 1), inverse);
        var a = new float3(near.X, near.Y, near.Z) / near.W;
        var b = new float3(far.X, far.Y, far.Z) / far.W;
        if (MathF.Abs(a.Y - b.Y) < 1e-6f)
            return null;
        var t = a.Y / (a.Y - b.Y);
        return t < 0 ? null : a + (b - a) * t;
    }
}
