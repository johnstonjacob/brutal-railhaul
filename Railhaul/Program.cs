// Railhaul: a small rail-freight tycoon game on BRUTAL (GLFW + Vulkan).
//
//   dotnet run -c Release                 play
//   dotnet run -c Release -- --selftest   check the game rules headless
//   dotnet run -c Release -- --seed 42    a particular map
//   dotnet run -c Release -- --demo       start with a line for each cargo already running

using Railhaul;
using Railhaul.Sim;

if (args.Contains("--selftest"))
    return SelfTest.Run();

var seed = Environment.TickCount;
var seedArg = Array.IndexOf(args, "--seed");
if (seedArg >= 0 && seedArg + 1 < args.Length)
    seed = int.Parse(args[seedArg + 1]);

var world = World.Generate(seed);
if (args.Contains("--demo"))
    Demo.Build(world);
Console.WriteLine($"Map seed {seed}, {world.Stations.Count / 2} demo line(s)");

using var game = new Game(world);
game.Run();
return 0;
