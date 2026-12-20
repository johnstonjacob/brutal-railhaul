using Brutal.Numerics;
using Railhaul.Gfx;
using Railhaul.Sim;

namespace Railhaul;

/// <summary>
/// Everything 2D: top bar, toolbar, tool hints, toasts, message log, world labels, info panels with buttons,
/// minimap, finance window and the goal banner. Drawn into <see cref="_hud"/> in framebuffer pixels (y down).
/// Layers: 0-1 world labels, 2 panel backgrounds, 3 panel text and bar backgrounds, 4 bar fills and markers.
/// </summary>
public sealed partial class Game
{
    static readonly float3 HudLight = new(0.92f, 0.92f, 0.88f);
    static readonly float3 HudDim = new(0.62f, 0.65f, 0.70f);
    static readonly float3 HudGold = new(1f, 0.82f, 0.30f);
    static readonly float3 HudGreen = new(0.50f, 0.95f, 0.50f);
    static readonly float3 HudRed = new(1f, 0.42f, 0.36f);
    static readonly float3 HudPanel = new(0.10f, 0.12f, 0.16f);
    static readonly float3 HudPanelHot = new(0.26f, 0.29f, 0.36f);
    static readonly float3 HudBarBack = new(0.22f, 0.24f, 0.29f);

    /// <summary>One line of an info panel; a non-negative <c>Bar</c> draws a little fill bar before the text.</summary>
    readonly record struct HudLine(string Text, float3 Color, float Bar = -1, float3 BarColor = default);

    /// <summary>Pixels per font cell: grows with the window height.</summary>
    static float HudScale(int2 size) => MathF.Max(2, MathF.Round(size.Y / 720f * 2.5f));

    /// <summary>The smaller text size used for labels, help and the message log.</summary>
    static float HudSmall(float px) => MathF.Max(1, MathF.Round(px * 2 / 3));

    partial void BuildHud(int2 size, float4x4 viewProj)
    {
        _hud.Clear();
        _buttons.Clear();
        _hudBlockers.Clear();
        var px = HudScale(size);

        HudWorldLabels(size, viewProj, px);
        HudTopBar(size, px);
        var toolbarY = HudToolbar(size, px);
        HudHintAndToast(size, px, toolbarY);
        HudMessages(size, px, toolbarY);
        HudMinimap(size, px);
        if (_selected != null)
            HudInfoPanel(px);
        if (_showFinances)
            HudFinances(size, px);
        HudGoalBanner(size, px);
    }

    // ---- small building blocks -----------------------------------------------------------------------------------

    /// <summary>A text button; returns its width. Registers the click area.</summary>
    float HudButtonAt(float x, float y, string label, float px, Action onClick, bool active = false, float3? color = null)
    {
        var w = Font.Measure(label, px) + 6 * px;
        var h = 9 * px;
        var hot = Inside(x, y, w, h);
        _hud.Rect(x, y, w, h, active ? HudGold : hot ? HudPanelHot : color ?? new float3(0.17f, 0.19f, 0.25f), 3);
        Font.Draw(_hud, label, x + 3 * px, y + 2 * px, px, active ? HudPanel : HudLight, 4);
        _buttons.Add(new HudButton(x, y, w, h, onClick));
        return w;
    }

    void HudPanelRect(float x, float y, float w, float h)
    {
        _hud.Rect(x, y, w, h, HudPanel, 2);
        _hudBlockers.Add((x, y, w, h));
    }

    void HudBar(float x, float y, float w, float h, float fraction, float3 color)
    {
        _hud.Rect(x, y, w, h, HudBarBack, 3);
        var f = Math.Clamp(fraction, 0, 1);
        if (f > 0)
            _hud.Rect(x, y, MathF.Max(1, w * f), h, color, 4);
    }

    // ---- world labels and popups ---------------------------------------------------------------------------------

    void HudWorldLabels(int2 size, in float4x4 viewProj, float px)
    {
        var small = HudSmall(px);
        if (_camera.Distance < 80)
        {
            foreach (var ind in _world.Industries)
                HudLabel(new float3(ind.X + 1, 2.2f, ind.Y + 1), ind.Name, viewProj, size, small, HudDim);
            foreach (var st in _world.Stations)
                HudLabel(new float3(st.Tile.X + 0.5f, 1.0f, st.Tile.Y + 0.5f), st.Name, viewProj, size, small, HudLight);
        }
        if (_camera.Distance < 120)
            foreach (var town in _world.Towns)
                HudLabel(new float3(town.Center.X + 0.5f, 3f, town.Center.Y + 0.5f), $"{town.Name} {town.Population:N0}", viewProj, size, px, HudGold);
        foreach (var (time, x, y, text) in _world.Popups)
        {
            var age = _world.Time - time;
            HudLabel(new float3(x, 1.4f + age * 0.8f, y), text, viewProj, size, px, HudGold);
        }
    }

    void HudLabel(float3 world, string text, in float4x4 viewProj, int2 size, float px, float3 color)
    {
        var clip = float4.Transform(new float4(world, 1), viewProj);
        if (clip.W <= 0.01f)
            return;
        float sx = (clip.X / clip.W + 1) / 2 * size.X, sy = (clip.Y / clip.W + 1) / 2 * size.Y;
        var tw = Font.Measure(text, px);
        if (sx + tw / 2 < 0 || sx - tw / 2 > size.X || sy < 0 || sy > size.Y)
            return;
        sx = MathF.Round(sx - tw / 2);
        sy = MathF.Round(sy);
        _hud.Rect(sx - px, sy - px, tw + 2 * px, 7 * px, new float3(0.08f, 0.09f, 0.11f), 0);
        Font.Draw(_hud, text, sx, sy, px, color, 1);
    }

    // ---- top bar -------------------------------------------------------------------------------------------------

    void HudTopBar(int2 size, float px)
    {
        float w = size.X;
        var barH = 9 * px;
        _hud.Rect(0, 0, w, barH, HudPanel, 2);
        _hudBlockers.Add((0, 0, w, barH));
        var y = 2 * px;
        var x = 3 * px;
        x = HudText("RAILHAUL", x, y, px, HudGold) + 8 * px;
        x = HudText($"${_world.Money:N0}", x, y, px, _world.Money >= 0 ? HudGreen : HudRed) + 8 * px;
        x = HudText(_world.DateText, x, y, px, HudLight) + 6 * px;

        if (_dayNight)
        {
            // Sun or moon, and the clock.
            var phase = _world.DayPhase;
            var isDay = phase is > 0.25f and < 0.75f;
            var icon = isDay ? new float3(1f, 0.85f, 0.25f) : new float3(0.75f, 0.82f, 1f);
            _hud.Rect(x, y, 5 * px, 5 * px, icon, 3);
            if (!isDay)
                _hud.Rect(x + 2 * px, y, 3 * px, 3 * px, HudPanel, 4); // crescent
            var minutes = (int)(phase * 24 * 60);
            x = HudText($"{minutes / 60:00}:{minutes % 60 / 10 * 10:00}", x + 7 * px, y, px, HudDim) + 8 * px;
        }

        var population = _world.Towns.Sum(t => t.Population);
        x = HudText($"POP {population:N0}", x, y, px, HudLight) + 8 * px;
        var speed = _speed == 0 ? "PAUSED" : $"SPEED x{_speed}";
        x = HudText(speed, x, y, px, _speed == 0 ? HudRed : HudDim) + 8 * px;

        var small = HudSmall(px);
        var help = "WASD/RMB PAN  WHEEL ZOOM  Q E ROTATE  SPACE PAUSE  TAB SPEED  F MONEY  N NIGHT  F5 SAVE  F9 LOAD";
        var hw = Font.Measure(help, small);
        if (x + hw + 3 * px < w)
            Font.Draw(_hud, help, w - hw - 3 * px, (barH - 5 * small) / 2, small, HudDim, 3);
    }

    float HudText(string text, float x, float y, float px, float3 color, int layer = 3)
    {
        Font.Draw(_hud, text, x, y, px, color, layer);
        return x + Font.Measure(text, px);
    }

    // ---- toolbar, hint, toast, messages --------------------------------------------------------------------------

    /// <summary>Draws the tool buttons along the bottom; returns their top edge.</summary>
    float HudToolbar(int2 size, float px)
    {
        (Tool Tool, string Label)[] tools = [(Tool.Inspect, "1 INSPECT"), (Tool.Rail, "2 TRACK"), (Tool.Station, "3 STATION"), (Tool.Train, "4 TRAIN"), (Tool.Bulldoze, "5 BULLDOZE")];
        var x = 3 * px;
        var y = size.Y - 12 * px;
        foreach (var (tool, label) in tools)
        {
            var t = tool;
            x += HudButtonAt(x, y, label, px, () => SetTool(t), active: tool == _tool) + 2 * px;
        }
        x += 4 * px;
        HudButtonAt(x, y, "F FINANCES", px, () => _showFinances = !_showFinances, active: _showFinances);
        return y;
    }

    void HudHintAndToast(int2 size, float px, float toolbarY)
    {
        var hint = _tool switch
        {
            Tool.Inspect => "CLICK A TRAIN, STATION, INDUSTRY OR TOWN FOR DETAILS",
            Tool.Rail => _dragStart is { } s && _hover is { } e
                ? HudRailHint(World.PlanRail(s, e))
                : _hover is { } h && _world.Terrain[h.X, h.Y] == Terrain.Water
                    ? $"WATER: TRACK HERE IS A BRIDGE - ${World.BridgeCost} A TILE"
                    : $"DRAG TO LAY TRACK - ${World.RailCost} A TILE, +${World.ClearForestCost} IN FOREST, ${World.BridgeCost} ON WATER",
            Tool.Station => $"CLICK STRAIGHT TRACK - ${World.StationCost:N0}. SERVES WHAT IS IN THE BLUE SQUARE",
            Tool.Train => _trainFrom is { } a
                ? $"FROM {_world.StationById(a)?.Name}: NOW CLICK THE OTHER STATION (ESC CANCELS)"
                : $"CLICK THE FIRST STATION - A {TrainModel.All[_world.BestModel].Name} TRAIN COSTS ${TrainModel.All[_world.BestModel].Price:N0}",
            _ => $"REMOVE TRACK OR A STATION, SELL A TRAIN, OR DEMOLISH A HOUSE FOR ${World.DemolishHouseCost:N0}",
        };
        var hw = Font.Measure(hint, px);
        _hud.Rect(0, toolbarY - 10 * px, hw + 6 * px, 9 * px, HudPanel, 2);
        Font.Draw(_hud, hint, 3 * px, toolbarY - 8 * px, px, HudLight, 3);

        if (_realTime < _toast.Until)
        {
            var tw = Font.Measure(_toast.Text, px);
            var tx = MathF.Round(size.X / 2f - tw / 2);
            _hud.Rect(tx - 3 * px, toolbarY - 22 * px, tw + 6 * px, 9 * px, new float3(0.6f, 0.12f, 0.10f), 3);
            Font.Draw(_hud, _toast.Text, tx, toolbarY - 20 * px, px, HudLight, 4);
        }
    }

    string HudRailHint(List<Point> path)
    {
        var cost = _world.RailCostFor(path, out var error);
        if (error != null)
            return error;
        var bridges = path.Count(p => _world.InBounds(p) && _world.Rail[p.X, p.Y] == 0 && _world.Terrain[p.X, p.Y] == Terrain.Water);
        return bridges > 0 ? $"{path.Count} TILES ({bridges} BRIDGE) - ${cost:N0}" : $"{path.Count} TILES - ${cost:N0}";
    }

    void HudMessages(int2 size, float px, float toolbarY)
    {
        var small = HudSmall(px);
        var y = toolbarY + 9 * px; // bottom edge of the toolbar row
        for (var i = _world.Messages.Count - 1; i >= 0 && i >= _world.Messages.Count - 5; i--)
        {
            var (time, text) = _world.Messages[i];
            var tw = Font.Measure(text, small);
            y -= 7 * small + px;
            var fresh = _world.Time - time < 1.5f;
            _hud.Rect(size.X - tw - 6 * px, y - small, tw + 4 * px, 7 * small, fresh ? new float3(0.20f, 0.22f, 0.12f) : HudPanel, 2);
            Font.Draw(_hud, text, size.X - tw - 4 * px, y, small, fresh ? HudGold : HudLight, 3);
        }
    }

    // ---- info panel ----------------------------------------------------------------------------------------------

    void HudInfoPanel(float px)
    {
        var lines = new List<HudLine>();
        var actions = new List<(string Label, Action OnClick, bool Active)>();
        string title;
        switch (_selected)
        {
            case Train t:
                title = HudTrainInfo(t, lines, actions);
                break;
            case Station st:
                title = HudStationInfo(st, lines);
                break;
            case Industry ind:
                title = HudIndustryInfo(ind, lines);
                break;
            case Town town:
                title = HudTownInfo(town, lines);
                break;
            default:
                return;
        }

        var lineH = Font.LineHeight(px);
        var barW = 24 * px;
        var textW = lines.Count == 0 ? 0 : lines.Max(l => Font.Measure(l.Text, px) + (l.Bar >= 0 ? barW + 3 * px : 0));
        var buttonsW = actions.Sum(a => Font.Measure(a.Label, px) + 8 * px);
        var close = "X";
        var titleW = Font.Measure(title, px) + Font.Measure(close, px) + 14 * px;
        var w = MathF.Max(MathF.Max(textW, buttonsW), titleW) + 8 * px;
        var h = (lines.Count + 1) * lineH + 6 * px + (actions.Count > 0 ? 11 * px : 0);
        float x = 3 * px, y = 12 * px;
        HudPanelRect(x, y, w, h);
        Font.Draw(_hud, title, x + 4 * px, y + 3 * px, px, HudGold, 3);
        HudButtonAt(x + w - Font.Measure(close, px) - 7 * px, y + px, close, px, () =>
        {
            _selected = null;
            _follow = null;
        });

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var ly = y + 3 * px + (i + 1) * lineH;
            var tx = x + 4 * px;
            if (line.Bar >= 0)
            {
                HudBar(tx, ly, barW, 5 * px, line.Bar, line.BarColor);
                tx += barW + 3 * px;
            }
            Font.Draw(_hud, line.Text, tx, ly, px, line.Color, 3);
        }

        var bx = x + 4 * px;
        var by = y + h - 11 * px;
        foreach (var (label, onClick, active) in actions)
            bx += HudButtonAt(bx, by, label, px, onClick, active) + 2 * px;
    }

    string HudTrainInfo(Train t, List<HudLine> lines, List<(string, Action, bool)> actions)
    {
        var a = _world.StationById(t.StationA)?.Name ?? "?";
        var b = _world.StationById(t.StationB)?.Name ?? "?";
        var dest = _world.StationById(t.Destination)?.Name ?? "?";
        lines.Add(new($"{a} - {b}", HudLight));
        var (status, color) = t.State switch
        {
            TrainState.Moving => ($"HEADING TO {dest} AT {t.Speed:0.0} TILES/S", HudLight),
            TrainState.Loading => t.FullLoad && t.Load < t.Capacity ? ($"WAITING FOR A FULL LOAD, THEN {dest}", HudGold) : ($"LOADING, NEXT STOP {dest}", HudLight),
            TrainState.Waiting => ("WAITING FOR A CLEAR LINE", HudGold),
            _ => ($"NO ROUTE TO {dest} - CHECK THE TRACK", HudRed),
        };
        lines.Add(new(status, color));
        var fill = t.Load / (float)t.Capacity;
        lines.Add(t.Load > 0 && t.Cargo is { } c
            ? new($"{t.Load}/{t.Capacity} {Cargo.Name(c)}", HudLight, fill, CargoColor(c))
            : new($"EMPTY (HOLDS {t.Capacity})", HudDim, 0, HudDim));
        lines.Add(new($"PROFIT THIS YEAR: ${t.ProfitThisYear:N0}", t.ProfitThisYear >= 0 ? HudGreen : HudRed));
        lines.Add(new($"PROFIT LAST YEAR: ${t.ProfitLastYear:N0}", t.ProfitLastYear >= 0 ? HudLight : HudRed));
        lines.Add(new($"DELIVERIES {t.Trips}   TOP SPEED {t.Info.MaxSpeed:0.#}   RUNS ${t.Info.MonthlyCost:N0}/MONTH", HudDim));

        actions.Add((t.FullLoad ? "FULL LOAD: ON" : "FULL LOAD: OFF", () => t.FullLoad = !t.FullLoad, t.FullLoad));
        var best = _world.BestModel;
        if (best > t.Model)
        {
            var cost = TrainModel.All[best].Price - t.Info.Price / 2;
            actions.Add(($"UPGRADE TO {TrainModel.All[best].Name} ${cost:N0}", () => Report(_world.UpgradeTrain(t)), false));
        }
        actions.Add((_follow == t ? "FOLLOWING" : "FOLLOW", () => _follow = _follow == t ? null : t, _follow == t));
        actions.Add(($"SELL ${t.Info.Price / 2:N0}", () => Report(_world.SellTrain(t)), false));
        return $"{t.Info.Name} TRAIN {t.Id}";
    }

    string HudStationInfo(Station st, List<HudLine> lines)
    {
        var any = false;
        for (var c = 0; c < Cargo.Count; c++)
        {
            if (st.Waiting[c] <= 0)
                continue;
            any = true;
            lines.Add(new($"{st.Waiting[c]} {Cargo.Name((CargoType)c)} WAITING", HudLight, st.Waiting[c] / (float)Station.MaxWaiting, CargoColor((CargoType)c)));
        }
        if (!any)
            lines.Add(new("NOTHING WAITING", HudDim));
        var accepts = Enumerable.Range(0, Cargo.Count).Where(c => st.Accepts((CargoType)c)).Select(c => Cargo.Name((CargoType)c)).ToList();
        lines.Add(new("ACCEPTS: " + (accepts.Count == 0 ? "NOTHING" : string.Join(", ", accepts)), HudLight));
        foreach (var i in st.Catchment)
            lines.Add(new("SERVES " + i.Name, HudDim));
        if (st.Town != null)
            lines.Add(new(st.HouseCount >= Station.HousesToAccept
                ? $"SERVES {st.Town.Name}: {st.HouseCount} HOUSES"
                : $"{st.HouseCount} HOUSES NEARBY - NEEDS {Station.HousesToAccept} FOR TOWN CARGO", HudDim));
        else if (st.Catchment.Count == 0)
            lines.Add(new("NOTHING NEARBY", HudRed));
        lines.Add(new($"TRAINS: {_world.Trains.Count(t => t.StationA == st.Id || t.StationB == st.Id)}", HudLight));
        return st.Name + " STATION";
    }

    string HudIndustryInfo(Industry ind, List<HudLine> lines)
    {
        if (ind.Accepts is { } input && ind.Produces is { } output)
            lines.Add(new($"TURNS {Cargo.Name(input)} INTO {Cargo.Name(output)}", HudGold));
        if (ind.IsPrimary && ind.Produces is { } p)
        {
            lines.Add(new($"PRODUCES ABOUT {ind.Rate} {Cargo.Name(p)} A MONTH", HudLight));
            var share = ind.ProducedLastMonth == 0 ? 0 : ind.TransportedLastMonth / (float)ind.ProducedLastMonth;
            lines.Add(new($"LAST MONTH {ind.ProducedLastMonth} MADE, {ind.TransportedLastMonth} SHIPPED", HudLight, share, CargoColor(p)));
        }
        else if (ind.Produces is { } made)
        {
            lines.Add(new($"LAST MONTH MADE {ind.ProducedLastMonth} {Cargo.Name(made)}, {ind.TransportedLastMonth} SHIPPED", HudLight));
            if (ind.InputStock > 0)
                lines.Add(new($"PROCESSING {ind.InputStock} {Cargo.Name(ind.Accepts!.Value)}", HudDim));
        }
        if (ind.Accepts is { } acc)
        {
            lines.Add(new($"BUYS {Cargo.Name(acc)} - {ind.DeliveredThisYear} DELIVERED THIS YEAR", HudLight));
            foreach (var o in _world.Industries.Where(o => o.Produces == acc && o.IsPrimary).OrderBy(o => o.Center.Manhattan(ind.Center)).Take(2))
                lines.Add(new($"SUPPLIER: {o.Name} ({o.Center.Manhattan(ind.Center)} TILES)", HudDim));
        }
        if (ind.Produces is { } prod)
        {
            if (Cargo.ForTowns(prod))
            {
                foreach (var t in _world.Towns.OrderBy(t => t.Center.Manhattan(ind.Center)).Take(2))
                    lines.Add(new($"BUYER: {t.Name} TOWN ({t.Center.Manhattan(ind.Center)} TILES)", HudDim));
            }
            else
            {
                foreach (var o in _world.Industries.Where(o => o.Accepts == prod).OrderBy(o => o.Center.Manhattan(ind.Center)).Take(2))
                    lines.Add(new($"BUYER: {o.Name} ({o.Center.Manhattan(ind.Center)} TILES)", HudDim));
            }
        }
        var served = _world.Stations.Any(s => s.Catchment.Contains(ind));
        if (!served)
            lines.Add(new("NO STATION YET - BUILD ONE WITHIN 3 TILES", HudRed));
        return ind.Name;
    }

    string HudTownInfo(Town town, List<HudLine> lines)
    {
        lines.Add(new($"POPULATION {town.Population:N0} IN {town.Houses.Count} HOUSES", HudLight));
        var d = town.DeliveredLastMonth;
        lines.Add(new($"LAST MONTH: {d[(int)CargoType.Passengers]} PASSENGERS", HudLight, d[(int)CargoType.Passengers] / 200f, CargoColor(CargoType.Passengers)));
        lines.Add(new($"LAST MONTH: {d[(int)CargoType.Food]} FOOD", HudLight, d[(int)CargoType.Food] / 100f, CargoColor(CargoType.Food)));
        lines.Add(new($"LAST MONTH: {d[(int)CargoType.Goods]} GOODS", HudLight, d[(int)CargoType.Goods] / 100f, CargoColor(CargoType.Goods)));
        var served = _world.Stations.Any(s => s.Town == town && s.HouseCount >= Station.HousesToAccept);
        lines.Add(served
            ? new("GROWS WITH PASSENGERS, FOOD AND GOODS", HudDim)
            : new("NO STATION YET - PASSENGERS ARE WAITING", HudRed));
        lines.Add(new("GOODS MAKE ITS HOUSES TALLER", HudDim));
        return town.Name;
    }

    // ---- minimap -------------------------------------------------------------------------------------------------

    void HudMinimap(int2 size, float px)
    {
        var n = _world.Size;
        var tile = MathF.Max(1, MathF.Floor(MathF.Min(size.Y * 0.26f, 260) / n));
        var side = tile * n;
        var x0 = size.X - side - 4 * px;
        var y0 = 12 * px;
        _hud.Rect(x0 - px, y0 - px, side + 2 * px, side + 2 * px, HudPanel, 2);

        // One rectangle per horizontal run of the same colour.
        for (var y = 0; y < n; y++)
        {
            var start = 0;
            var color = HudMinimapColor(0, y);
            for (var x = 1; x <= n; x++)
            {
                var c = x < n ? HudMinimapColor(x, y) : default;
                if (x < n && c.Equals(color))
                    continue;
                _hud.Rect(x0 + start * tile, y0 + y * tile, (x - start) * tile, tile, color, 3);
                start = x;
                color = c;
            }
        }

        foreach (var t in _world.Trains)
        {
            var (hx, hy) = t.HeadPosition;
            var dot = MathF.Max(2, tile * 1.5f);
            _hud.Rect(x0 + hx * tile - dot / 2, y0 + hy * tile - dot / 2, dot, dot, t == _follow ? HudGold : new float3(1f, 1f, 1f), 4);
        }

        // Camera marker: a square around the view centre, sized by the zoom.
        var target = _camera.Target;
        var r = Math.Clamp(_camera.Distance * 0.45f, 3, n / 2f) * tile;
        float cx = x0 + target.X * tile, cy = y0 + target.Z * tile;
        var lw = MathF.Max(1, tile * 0.6f);
        var marker = new float3(1f, 0.9f, 0.3f);
        float l = MathF.Max(x0, cx - r), rgt = MathF.Min(x0 + side, cx + r), top = MathF.Max(y0, cy - r), bot = MathF.Min(y0 + side, cy + r);
        if (rgt > l && bot > top)
        {
            _hud.Rect(l, top, rgt - l, lw, marker, 4);
            _hud.Rect(l, bot - lw, rgt - l, lw, marker, 4);
            _hud.Rect(l, top, lw, bot - top, marker, 4);
            _hud.Rect(rgt - lw, top, lw, bot - top, marker, 4);
        }

        _buttons.Add(new HudButton(x0, y0, side, side, () =>
        {
            var tx = Math.Clamp((_mouse.X - x0) / tile, 0, n);
            var ty = Math.Clamp((_mouse.Y - y0) / tile, 0, n);
            _camera.Target = new float3(tx, 0, ty);
            _follow = null;
        }));
    }

    float3 HudMinimapColor(int x, int y)
    {
        var w = _world;
        if (w.StationAt[x, y] >= 0)
            return new float3(0.95f, 0.30f, 0.25f);
        if (w.IndustryAt[x, y] >= 0)
            return w.Industries[w.IndustryAt[x, y]].Kind switch
            {
                IndustryKind.CoalMine => new float3(0.15f, 0.15f, 0.16f),
                IndustryKind.PowerPlant => new float3(0.75f, 0.75f, 0.80f),
                IndustryKind.LumberCamp => new float3(0.55f, 0.36f, 0.20f),
                IndustryKind.Sawmill => new float3(0.85f, 0.65f, 0.40f),
                IndustryKind.Farm => new float3(0.92f, 0.80f, 0.30f),
                _ => new float3(0.35f, 0.55f, 0.90f),
            };
        if (w.Rail[x, y] != 0)
            return new float3(0.30f, 0.26f, 0.24f);
        if (w.HouseAt[x, y] != null)
            return new float3(0.80f, 0.55f, 0.45f);
        if (w.Road[x, y])
            return new float3(0.55f, 0.55f, 0.55f);
        return w.Terrain[x, y] switch
        {
            Terrain.Water => new float3(0.22f, 0.42f, 0.68f),
            Terrain.Forest => new float3(0.20f, 0.42f, 0.20f),
            _ => new float3(0.42f, 0.62f, 0.30f),
        };
    }

    // ---- finances ------------------------------------------------------------------------------------------------

    void HudFinances(int2 size, float px)
    {
        var lineH = Font.LineHeight(px);
        var w = MathF.Min(size.X - 20 * px, 150 * px);
        var chartH = 40 * px;
        var h = chartH + 8 * lineH + 10 * px;
        var x = MathF.Round(size.X / 2f - w / 2);
        var y = MathF.Round(size.Y / 2f - h / 2);
        HudPanelRect(x, y, w, h);
        Font.Draw(_hud, "FINANCES", x + 4 * px, y + 3 * px, px, HudGold, 3);
        HudButtonAt(x + w - Font.Measure("X", px) - 7 * px, y + px, "X", px, () => _showFinances = false);

        // Bar chart: income up, expenses down, one pair per month.
        var history = _world.History;
        var cx = x + 4 * px;
        var cy = y + 3 * px + lineH + px;
        var cw = w - 8 * px;
        _hud.Rect(cx, cy, cw, chartH, new float3(0.07f, 0.08f, 0.11f), 3);
        var mid = cy + chartH / 2;
        _hud.Rect(cx, mid, cw, MathF.Max(1, px / 3), HudDim, 4);
        var peak = Math.Max(1, history.Count == 0 ? 1 : history.Max(m => Math.Max(m.Income, m.Expense)));
        peak = Math.Max(peak, Math.Max(_world.IncomeThisMonth, _world.ExpenseThisMonth));
        const int slots = 36;
        var slotW = cw / slots;
        var barW = MathF.Max(1, slotW - MathF.Max(1, px / 2));
        var months = history.Select(m => (m.Income, m.Expense, Current: false)).Append((_world.IncomeThisMonth, _world.ExpenseThisMonth, true)).TakeLast(slots).ToList();
        for (var i = 0; i < months.Count; i++)
        {
            var (inc, exp, current) = months[i];
            var bx = cx + cw - (months.Count - i) * slotW;
            var ih = (chartH / 2 - px) * inc / peak;
            var eh = (chartH / 2 - px) * exp / peak;
            if (ih > 0)
                _hud.Rect(bx, mid - ih, barW, ih, current ? new float3(0.35f, 0.65f, 0.35f) : HudGreen, 4);
            if (eh > 0)
                _hud.Rect(bx, mid + MathF.Max(1, px / 3), barW, eh, current ? new float3(0.65f, 0.30f, 0.28f) : HudRed, 4);
        }
        var small = HudSmall(px);
        Font.Draw(_hud, $"${peak:N0}", cx + px, cy + px, small, HudDim, 4);
        Font.Draw(_hud, "INCOME UP, COSTS DOWN, ONE BAR A MONTH", cx + px, cy + chartH - 6 * small, small, HudDim, 4);

        var ty = cy + chartH + 2 * px;
        var lastYear = history.TakeLast(12).ToList();
        long yearIn = lastYear.Sum(m => m.Income), yearOut = lastYear.Sum(m => m.Expense);
        var trainValue = _world.Trains.Sum(t => (long)t.Info.Price / 2);
        var company = _world.Money + trainValue + _world.Stations.Count * (long)World.StationCost / 2;
        void Line(string text, float3 color)
        {
            Font.Draw(_hud, text, x + 4 * px, ty, px, color, 3);
            ty += lineH;
        }
        Line($"THIS MONTH: +${_world.IncomeThisMonth:N0}  -${_world.ExpenseThisMonth:N0}", HudLight);
        Line($"LAST 12 MONTHS: +${yearIn:N0}  -${yearOut:N0}  = ${yearIn - yearOut:N0}", yearIn >= yearOut ? HudGreen : HudRed);
        Line($"CASH ${_world.Money:N0}   TRAINS {_world.Trains.Count} (WORTH ${trainValue:N0})", HudLight);
        Line($"COMPANY VALUE ${company:N0}", HudGold);
        var best = _world.Trains.OrderByDescending(t => t.ProfitLastYear + t.ProfitThisYear).FirstOrDefault();
        if (best != null)
            Line($"BEST EARNER: TRAIN {best.Id} (${best.ProfitThisYear:N0} THIS YEAR)", HudDim);
        else
            Line("NO TRAINS YET", HudDim);

        ty += px;
        Font.Draw(_hud, _world.GoalReached ? "GOAL REACHED - RAIL TYCOON!" : $"GOAL: ${World.Goal:N0} CASH", x + 4 * px, ty, px, HudGold, 3);
        ty += lineH;
        HudBar(x + 4 * px, ty, w - 8 * px, 5 * px, _world.Money / (float)World.Goal, _world.GoalReached ? HudGold : HudGreen);
    }

    // ---- goal banner ---------------------------------------------------------------------------------------------

    void HudGoalBanner(int2 size, float px)
    {
        if (!_world.GoalReached)
            return;
        var age = _world.Time - _world.GoalTime;
        if (age is < 0 or >= 8)
            return;
        var big = px * 4;
        var title = "RAIL TYCOON!";
        var sub = $"${World.Goal:N0} REACHED IN {_world.Year} - KEEP BUILDING!";
        var tw = Font.Measure(title, big);
        var sw = Font.Measure(sub, px);
        var w = MathF.Max(tw, sw) + 16 * px;
        var h = 7 * big + 12 * px;
        var x = MathF.Round(size.X / 2f - w / 2);
        var y = MathF.Round(size.Y * 0.28f);
        // A little pulse so it catches the eye.
        var pulse = 0.85f + 0.15f * MathF.Sin(_realTime * 6);
        _hud.Rect(x, y, w, h, HudPanel, 3);
        _hud.Rect(x, y, w, px, HudGold, 4);
        _hud.Rect(x, y + h - px, w, px, HudGold, 4);
        Font.Draw(_hud, title, MathF.Round(size.X / 2f - tw / 2), y + 4 * px, big, HudGold * pulse, 4);
        Font.Draw(_hud, sub, MathF.Round(size.X / 2f - sw / 2), y + 6 * px + 5 * big, px, HudLight, 4);
    }
}
