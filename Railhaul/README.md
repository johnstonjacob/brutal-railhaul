# Railhaul

A rail-freight tycoon game built on [BRUTAL](https://github.com/ahwootech/BRUTAL) with GLFW and Vulkan.
You lay track, open stations and run trains between industries and towns. You feed the supply chains, watch towns
grow and work your way from steam to electric. The goal is to reach **$1,000,000**.

```powershell
dotnet run -c Release                    # new random map
dotnet run -c Release -- --demo          # starts with a working line for every cargo
dotnet run -c Release -- --seed 7        # a particular map
dotnet run -c Release -- --selftest      # headless rule checks (exit code = failures)
```

## How to play

1. Press **1** (Inspect) and click an industry or a town. The panel shows what it makes, what it needs, and who
   supplies or buys it.
2. Press **2** (Track) and drag to lay track. Green means it can be built; red means it can't. You can build across
   water as a bridge, at a higher price.
3. Press **3** (Station) and click straight track. The blue square shows what the station will serve.
4. Press **4** (Train), click one station, then click the other. The train always runs the newest locomotive on
   sale.

### Cargo and supply chains

| Cargo | From | To | Pay per unit per tile |
|---|---|---|---|
| Coal | Coal mine | Power plant | $6 |
| Wood | Lumber camp | Sawmill | $7 |
| Grain | Farm | Food plant | $8 |
| Goods | Sawmill (made from delivered wood) | Towns | $13 |
| Food | Food plant (made from delivered grain) | Towns | $11 |
| Passengers | Towns | Towns | $9 |

How the economy responds:
- **Secondary industries** turn everything delivered into output, so a wood line feeds a goods line.
- **Towns** grow with the passengers, food and goods they receive, and goods make their houses taller.
- **Primary industries** that are well served sometimes increase production. Neglected ones may cut back.

### Trains

| Locomotive | Available | Speed | Capacity | Price | Running cost |
|---|---|---|---|---|---|
| Steam | 1950 | 4 | 40 | $12,000 | $400/month |
| Diesel | 1962 | 6.5 | 60 | $24,000 | $700/month |
| Electric | 1976 | 9.5 | 90 | $40,000 | $1,000/month |

- **Track reservation.** Trains reserve their whole route before they leave, so they never collide. A second train on a single-track line waits for a clear line. Building a parallel track lets them pass, because trains take any free route.
- **Train panel buttons:**
  - **Full load** waits at the station until the train is full.
  - **Upgrade** swaps in the newest locomotive for its price minus half the old one.
  - **Follow** keeps the camera on the train.
  - **Sell** refunds half the price.

### Controls

| Input | Action |
|---|---|
| 1-5 | Inspect, Track, Station, Train, Bulldoze |
| WASD / arrows, right-drag | Pan the map |
| Mouse wheel | Zoom |
| Q / E | Rotate the view 90° |
| Minimap click | Jump the camera there |
| Space | Pause |
| Tab | Change speed (x1 / x2 / x4) |
| F | Finances window |
| N | Turn the day/night cycle on or off |
| F5 / F9 | Save / load (`railhaul.sav`) |
| Esc | Cancel, deselect, stop following |

Bulldoze (5) removes track and stations, sells trains, and demolishes houses for $1,500. Town streets can't be removed.

## How it's built

| File | What it does |
|---|---|
| `Sim/World.cs` | All game rules: map and town generation, track, pathfinding with reservations, stations, trains, economy, growth |
| `Sim/Types.cs` | Cargo, industries, towns and houses, stations, locomotive models, trains |
| `Sim/SaveGame.cs` | Binary save/load of the complete game state |
| `Sim/SelfTest.cs` | Headless rule checks (`--selftest`) |
| `Sim/Demo.cs` | `--demo`: auto-builds a line for every cargo |
| `Gfx/Renderer.cs` | Vulkan setup and swapchain. One pipeline draws the 3D world and then the HUD. Day/night lighting comes in through push constants. |
| `Gfx/MeshBatch.cs` | Boxes and quads rebuilt on the CPU each frame and uploaded in one buffer. A normal of length 2 marks a surface that glows at night. |
| `Gfx/Font.cs` | A 3×5 pixel font drawn as rectangles |
| `Game.cs` | Window, main loop, input, tools, camera, lighting |
| `Scene.cs` | The 3D world: terrain, water, roads, houses, bridges, industries, locomotives, wagons, smoke and confetti |
| `Hud.cs` | Top bar, toolbar, labels, info panels with buttons, minimap, finances, goal banner |

Everything is made of coloured boxes, so the game has no asset files.

## Still simplified

- Track joins tile edges at 90°. There are no diagonals or slopes.
- Each train runs between two stations only (no multi-stop orders).
- Stations are a single tile, and trains waiting at one can overlap visually.
- No sound.
- **Licence.** Before shipping this to anyone, BRUTAL's licence requires its logo before gameplay, its notice in the credits and `NOTICE.txt` alongside the product.
