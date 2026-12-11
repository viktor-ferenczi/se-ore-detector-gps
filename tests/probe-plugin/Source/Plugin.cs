using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Entities.Planet;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces;
using VRage;
using VRage.Game;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.ObjectBuilders;
using VRage.Plugins;
using VRageMath;

namespace OreGpsProbe;

// Test probe for the Ore Detector GPS to Script mod, .NET 10 only. Runs one script, picked by
// the side it runs on:
//  - offline (a game that is its own server, with a local player): builds an ore detector with
//    a PB at ORE_PROBE_SPOT and checks the lines, the PB, the mod storage, the scan period, the
//    copy button, trimming and turning it off. Checks which source served the ores: the mod's
//    own scan, with the Performance plugin refusing if it is loaded, and with the plugin, the
//    game's own ore detector scan while the player sits in the grid's cockpit.
//  - dedicated server: builds detectors A (the player's, 5 lines, with a PB), B (nobody's) and
//    C (someone else's) once a player is in, then follows what the client does to B and C.
//  - client of a dedicated server: checks what it sees and what its slider changes do.
// ORE_PROBE_DIR gets probe.log (ending in DONE), summary.txt (PASS or FAIL lines), lines.txt
// (the first lines of the offline detector) and cost.tsv (the scan cost, with ORE_PROBE_BENCH).
public class Plugin : IPlugin
{
    public void Init(object gameInstance)
    {
        Probe.Install();
        Probe.Log("loaded");
    }

    public void Update() => Probe.Tick();

    public void Dispose() { }
}

public static class Probe
{
    private static readonly string Dir = Environment.GetEnvironmentVariable("ORE_PROBE_DIR") ?? ".";
    private static readonly string Expect =
        Environment.GetEnvironmentVariable("ORE_PROBE_EXPECT") ?? "mod";
    private static readonly int BenchSeconds = int.Parse(
        Environment.GetEnvironmentVariable("ORE_PROBE_BENCH") ?? "0"
    );

    private const long StatsId = 266616070003L;
    private const string PropertyId = "OreGpsLines";
    private const string CopyId = "CopyOreGps";
    private static readonly Guid StorageKey = new("D4B1EA1D-7CA2-4F6B-8E65-7943BEFAB2C7");

    private static IEnumerator script;
    private static bool done;
    private static readonly List<string> Summary = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    // Game ore deposit query jobs (MyDepositQuery), per detector: count and CPU ticks
    private static readonly Dictionary<long, (int jobs, long ticks)> Jobs = new();

    [ThreadStatic]
    private static long jobStart;

    private static readonly Type QueryType = AccessTools.TypeByName(
        "Sandbox.Game.Entities.Cube.MyDepositQuery"
    );
    private static readonly PropertyInfo DetectorIdProperty = AccessTools.Property(
        QueryType,
        "DetectorId"
    );

    public static void Log(string text)
    {
        Directory.CreateDirectory(Dir);
        File.AppendAllText(Path.Combine(Dir, "probe.log"), $"{DateTime.UtcNow:HH:mm:ss} {text}\n");
    }

    private static void Check(string name, bool ok, string detail)
    {
        var line = $"{(ok ? "PASS" : "FAIL")} {name}: {detail}";
        Summary.Add(line);
        Log(line);
    }

    public static void Install()
    {
        new Harmony("OreGpsProbe").Patch(
            AccessTools.Method(QueryType, "ParallelTasks.IWork.DoWork"),
            prefix: new HarmonyMethod(typeof(Probe), nameof(DoWorkPrefix)),
            postfix: new HarmonyMethod(typeof(Probe), nameof(DoWorkPostfix))
        );
    }

    private static void DoWorkPrefix() => jobStart = Stopwatch.GetTimestamp();

    private static void DoWorkPostfix(object __instance)
    {
        var ticks = Stopwatch.GetTimestamp() - jobStart;
        var detector = (long)DetectorIdProperty.GetValue(__instance);
        lock (Jobs)
        {
            Jobs.TryGetValue(detector, out var j);
            Jobs[detector] = (j.jobs + 1, j.ticks + ticks);
        }
    }

    private static (int jobs, long ticks) JobsOf(long detector)
    {
        lock (Jobs)
            return Jobs.TryGetValue(detector, out var j) ? j : (0, 0);
    }

    public static void Tick()
    {
        if (done || MySession.Static?.Ready != true)
            return;
        try
        {
            script ??=
                Sync.IsDedicated ? ServerScript()
                : Sync.IsServer ? OfflineScript()
                : ClientScript();
            if (!script.MoveNext())
                Finish();
        }
        catch (Exception e)
        {
            Log("ERROR " + e);
            Check("probe", false, e.Message);
            Finish();
        }
    }

    private static void Finish()
    {
        done = true;
        File.WriteAllLines(Path.Combine(Dir, "summary.txt"), Summary);
        Log("DONE");
    }

    private static IEnumerable Wait(int seconds)
    {
        for (var frame = 0; frame < 60 * seconds; frame++)
            yield return null;
    }

    private static string F(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);

    #region The mod and the plugin

    // The mod's counters, through its stats message
    private static Dictionary<string, double> ModStats()
    {
        string text = null;
        MyAPIGateway.Utilities.SendModMessage(StatsId, (Action<string>)(s => text = s));
        if (text == null)
            return null;
        return text.Split(';')
            .Select(p => p.Split('='))
            .ToDictionary(p => p[0], p => double.Parse(p[1], CultureInfo.InvariantCulture));
    }

    private static double Stat(string name) =>
        (ModStats() ?? throw new Exception("the mod doesn't answer its stats message"))[name];

    // The Performance plugin's OreModData counters, if it is loaded
    private static Type OreModData() =>
        AppDomain
            .CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("Shared.Patches.OreModData"))
            .FirstOrDefault(t => t != null);

    private static long PluginCounter(string name) =>
        (long)(OreModData()?.GetProperty(name)?.GetValue(null) ?? -1L);

    private static Sandbox.Game.Gui.ITerminalControl Control(string id) =>
        Sandbox
            .Game.Gui.MyTerminalControlFactory.GetControls(typeof(MyOreDetector))
            .FirstOrDefault(c => c.Id == id);

    private static ITerminalProperty<float> Property(MyOreDetector detector) =>
        ((Sandbox.ModAPI.IMyTerminalBlock)detector).GetProperty(PropertyId)?.AsFloat()
        ?? throw new Exception("no OreGpsLines property");

    private static List<string> GpsLines(MyOreDetector detector)
    {
        detector.RefreshCustomInfo();
        return detector.CustomInfo.ToString().Split('\n').Where(l => l.StartsWith("GPS:")).ToList();
    }

    private static string Stored(MyOreDetector detector) =>
        detector
            .GetObjectBuilderCubeBlock(true)
            .ComponentContainer?.Components.Select(c => c.Component)
            .OfType<MyObjectBuilder_ModStorageComponent>()
            .SelectMany(c => c.Storage.Dictionary)
            .Where(p => p.Key == StorageKey)
            .Select(p => p.Value)
            .FirstOrDefault();

    // What the game last put on the clipboard: the platform setter is watched, which
    // MyClipboardHelper calls. Reading the OS clipboard back isn't reliable headless.
    private static string clipboard;

    private static void WatchClipboard()
    {
        var system = MyVRage.Platform.System;
        var map = system.GetType().GetInterfaceMap(typeof(IVRageSystem));
        var setter = map.TargetMethods[
            Array.FindIndex(map.InterfaceMethods, m => m.Name == "set_Clipboard")
        ];
        new Harmony("OreGpsProbe.Clipboard").Patch(
            setter,
            // First: LinuxCompat's own prefix on this setter returns false, which skips later prefixes
            prefix: new HarmonyMethod(typeof(Probe), nameof(ClipboardPrefix))
            {
                priority = Priority.First,
            }
        );
    }

    private static void ClipboardPrefix(string __0) => clipboard = __0;

    // Presses the "Copy ore GPS" button and returns what went to the clipboard
    private static string PressCopy(MyOreDetector detector)
    {
        clipboard = null;
        var button = (Sandbox.ModAPI.Interfaces.Terminal.IMyTerminalControlButton)Control(CopyId);
        if (button.Enabled(detector))
            button.Action(detector);
        return clipboard;
    }

    #endregion

    #region World

    private static MyPlanet Earth() =>
        MyPlanets
            .GetPlanets()
            .FirstOrDefault(p => p.Generator?.Id.SubtypeName?.StartsWith("Earth") == true)
        ?? throw new Exception("no Earth planet");

    // The same six points 2 m over Earth's surface in every run of the same world, as in the
    // Performance plugin's ore detector rig
    private static Vector3D Spot(out Vector3D up)
    {
        var name = Environment.GetEnvironmentVariable("ORE_PROBE_SPOT") ?? "earth1";
        var earth = Earth();
        var random = new Random(1607);
        var center = earth.PositionComp.GetPosition();
        for (var i = 0; i < 6; i++)
        {
            var dir = Vector3D.Normalize(
                new Vector3D(
                    random.NextDouble() - 0.5,
                    random.NextDouble() - 0.5,
                    random.NextDouble() - 0.5
                )
            );
            var surface = earth.GetClosestSurfacePointGlobal(
                center + dir * earth.MaximumRadius * 1.2
            );
            if ($"earth{i}" != name)
                continue;
            up = Vector3D.Normalize(surface - center);
            return surface + up * 2;
        }
        throw new Exception($"no spot {name}");
    }

    private static MyCubeGrid Spawn(
        string name,
        Vector3D position,
        Vector3D up,
        long owner,
        MyOwnershipShareModeEnum share,
        float range,
        string program = null,
        bool cockpit = false
    )
    {
        var grid = new MyObjectBuilder_CubeGrid
        {
            GridSizeEnum = MyCubeSize.Large,
            IsStatic = true,
            PersistentFlags = MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled,
            PositionAndOrientation = new MyPositionAndOrientation(
                MatrixD.CreateWorld(position, Vector3D.CalculatePerpendicularVector(up), up)
            ),
            CreatePhysics = true,
            DisplayName = name,
        };
        grid.CubeBlocks.Add(
            new MyObjectBuilder_BatteryBlock
            {
                SubtypeName = "LargeBlockBatteryBlock",
                Min = new SerializableVector3I(0, 0, 0),
                IntegrityPercent = 1,
                BuildPercent = 1,
                Owner = owner,
                ShareMode = share,
                CurrentStoredPower = 3f,
                MaxStoredPower = 3f,
                Enabled = true,
                ProducerEnabled = true,
            }
        );
        grid.CubeBlocks.Add(
            new MyObjectBuilder_OreDetector
            {
                SubtypeName = "LargeOreDetector",
                Min = new SerializableVector3I(0, 0, 1),
                IntegrityPercent = 1,
                BuildPercent = 1,
                Owner = owner,
                ShareMode = share,
                Enabled = true,
                DetectionRadius = range,
            }
        );
        if (program != null)
            grid.CubeBlocks.Add(
                new MyObjectBuilder_MyProgrammableBlock
                {
                    SubtypeName = "LargeProgrammableBlock",
                    Min = new SerializableVector3I(1, 0, 0),
                    IntegrityPercent = 1,
                    BuildPercent = 1,
                    Owner = owner,
                    ShareMode = share,
                    Enabled = true,
                    Program = program,
                }
            );
        if (cockpit)
            grid.CubeBlocks.Add(
                new MyObjectBuilder_Cockpit
                {
                    SubtypeName = "LargeBlockCockpitSeat",
                    // Clear of the ore detector, which is 1 x 1 x 2
                    Min = new SerializableVector3I(0, 0, 3),
                    IntegrityPercent = 1,
                    BuildPercent = 1,
                    Owner = owner,
                    ShareMode = share,
                }
            );
        MyEntities.RemapObjectBuilder(grid);
        return (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(grid, false);
    }

    // A script as a player would write it: copies the ore detector's custom info into its own
    // custom data every 100 frames
    private const string ReaderScript =
        @"
List<IMyOreDetector> detectors = new List<IMyOreDetector>();
public Program() { Runtime.UpdateFrequency = UpdateFrequency.Update100; }
public void Main(string argument, UpdateType updateSource)
{
    GridTerminalSystem.GetBlocksOfType(detectors);
    Me.CustomData = detectors.Count == 0 ? ""no detector"" : detectors[0].CustomInfo;
}
";

    private static MyOreDetector Detector(MyCubeGrid grid) =>
        grid.GetFatBlocks().OfType<MyOreDetector>().Single();

    private static IEnumerable WaitForPbCopy(
        MyCubeGrid grid,
        MyOreDetector detector,
        List<string> read
    )
    {
        var pb = grid.GetFatBlocks()
            .OfType<Sandbox.Game.Entities.Blocks.MyProgrammableBlock>()
            .Single();
        for (var frame = 0; frame < 60 * 30; frame++)
        {
            read.Clear();
            read.AddRange(pb.CustomData.Split('\n').Where(l => l.StartsWith("GPS:")));
            if (read.Count != 0 && read.SequenceEqual(GpsLines(detector)))
                yield break;
            yield return null;
        }
        Log($"PB: working {pb.IsWorking}, detailed info '{pb.DetailedInfo.ToString().Trim()}'");
    }

    private static readonly Regex LinePattern = new(
        @"^GPS:[^:]+:-?\d+\.\d\d:-?\d+\.\d\d:-?\d+\.\d\d:$"
    );

    #endregion

    #region Offline

    private static IEnumerator OfflineScript()
    {
        Log("world ready (offline)");
        WatchClipboard();
        foreach (var _ in Wait(5))
            yield return null;

        var stats = ModStats();
        Check("mod loaded", stats != null, $"stats {(stats == null ? "none" : "answered")}");
        if (stats == null)
            yield break;

        var plugin = OreModData() != null;
        Check(
            "plugin as expected",
            Expect == "plugin" ? plugin && stats["plugin"] == 1 : !plugin && stats["plugin"] == 0,
            $"expected {Expect}, Performance OreModData {(plugin ? "loaded" : "not loaded")}, mod sees plugin {stats["plugin"]}"
        );

        var spot = Spot(out var up);
        var range = BenchSeconds > 0 ? 250f : 150f;
        var player = MySession.Static.LocalPlayerId;
        var grid = Spawn(
            "OreGpsA",
            spot + up * 6,
            up,
            player,
            MyOwnershipShareModeEnum.All,
            range,
            ReaderScript,
            cockpit: true
        );
        foreach (var _ in Wait(2))
            yield return null;
        var detector = Detector(grid);
        Check(
            "detector working, controls",
            detector.IsWorking
                && Control(PropertyId)?.IsVisible(detector) == true
                && Control(CopyId)?.IsVisible(detector) == true,
            $"IsWorking {detector.IsWorking}, slider {Control(PropertyId) != null}, button {Control(CopyId) != null}"
        );
        var property = Property(detector);
        Check(
            "slider default 0",
            property.GetValue(detector) == 0f && GpsLines(detector).Count == 0,
            $"N {property.GetValue(detector)}"
        );

        if (BenchSeconds > 0)
        {
            foreach (var _ in Bench(detector, property))
                yield return null;
            yield break;
        }

        // 100: room for every ore in range, so the lines of two setups compare as sets
        var setAt = Clock.Elapsed.TotalSeconds;
        var before = ModStats();
        property.SetValue(detector, 100f);
        var lines = new List<string>();
        for (var frame = 0; frame < 60 * 15 && (lines = GpsLines(detector)).Count == 0; frame++)
            yield return null;
        Check(
            "gps lines",
            lines.Count is >= 1 and <= 100 && lines.All(LinePattern.IsMatch),
            $"{lines.Count} lines after {F(Clock.Elapsed.TotalSeconds - setAt)} s; first {lines.FirstOrDefault()}"
        );
        File.WriteAllLines(Path.Combine(Dir, "lines.txt"), lines.OrderBy(l => l));
        var position = detector.PositionComp.GetPosition();
        var farthest = lines
            .Select(l => l.Split(':'))
            .Select(p =>
                Vector3D.Distance(
                    position,
                    new Vector3D(
                        double.Parse(p[2], CultureInfo.InvariantCulture),
                        double.Parse(p[3], CultureInfo.InvariantCulture),
                        double.Parse(p[4], CultureInfo.InvariantCulture)
                    )
                )
            )
            .DefaultIfEmpty(0)
            .Max();
        Check(
            "gps within range",
            farthest <= range + 32 * 1.7320508,
            $"farthest {F(farthest)} m, range {range} m"
        );

        var read = new List<string>();
        foreach (var _ in WaitForPbCopy(grid, detector, read))
            yield return null;
        Check(
            "PB reads the lines",
            read.Count != 0 && read.SequenceEqual(GpsLines(detector)),
            $"the script copied {read.Count} GPS lines of {GpsLines(detector).Count}"
        );
        Check(
            "saved in mod storage",
            Stored(detector) == "100",
            $"stored {Stored(detector) ?? "nothing"}"
        );

        var copied = PressCopy(detector);
        Check(
            "copy button",
            copied != null
                && copied.Split('\n').Where(l => l.Length != 0).SequenceEqual(GpsLines(detector)),
            $"{copied?.Split('\n').Count(l => l.Length != 0) ?? 0} lines to the clipboard, {GpsLines(detector).Count} shown"
        );

        // The period and who served: about 3 scans in 32 s
        foreach (var _ in Wait(32))
            yield return null;
        var after = ModStats();
        double Delta(string name) => after[name] - before[name];
        var scans = Delta("ownScans") + Delta("pluginQueries");
        Check(
            "scan period",
            scans is >= 3 and <= 5,
            $"{scans} scans in {F(Clock.Elapsed.TotalSeconds - setAt)} s"
        );
        var jobs = JobsOf(detector.EntityId).jobs;
        if (Expect == "plugin")
            Check(
                "plugin refused, mod scanned",
                Delta("ownScans") >= 3
                    && Delta("pluginQueries") == 0
                    && Delta("pluginRefusals") >= 3
                    && jobs == 0,
                $"mod scans {Delta("ownScans")}, plugin queries {Delta("pluginQueries")}, refused {Delta("pluginRefusals")}; from the game's scan {PluginCounter("FromScan")}; game query jobs {jobs}"
            );
        else
            Check(
                "mod scanned, no game query",
                Delta("ownScans") >= 3 && Delta("pluginQueries") == 0 && jobs == 0,
                $"mod scans {Delta("ownScans")}, {after["cellsRead"]} cells, {F(after["scanMs"])} ms; game query jobs {jobs}"
            );

        // Seated in the grid's cockpit, the game's own ore detector scan runs for the detector
        var cockpit = grid.GetFatBlocks().OfType<MyCockpit>().Single();
        var character = MySession.Static.LocalCharacter;
        MyMultiplayer.TeleportControlledEntity(cockpit.PositionComp.GetPosition() + up * 3);
        foreach (var _ in Wait(2))
            yield return null;
        if (character != null)
            cockpit.RequestUse(VRage.Game.Entity.UseObject.UseActionEnum.Manipulate, character);
        for (
            var frame = 0;
            frame < 60 * 10 && MySession.Static.ControlledEntity != cockpit;
            frame++
        )
            yield return null;
        Log($"seated: {MySession.Static.ControlledEntity == cockpit}");
        foreach (var _ in Wait(12))
            yield return null;
        var seatedFromScan = PluginCounter("FromScan");
        var seatedMod = Stat("ownScans");
        var seatedJobs = JobsOf(detector.EntityId).jobs;
        foreach (var _ in Wait(32))
            yield return null;
        if (Expect == "plugin")
            Check(
                "seated: from the game's scan",
                MySession.Static.ControlledEntity == cockpit
                    && PluginCounter("FromScan") - seatedFromScan >= 2
                    && Stat("ownScans") == seatedMod,
                $"from the game's scan {PluginCounter("FromScan") - seatedFromScan}, mod scans {Stat("ownScans") - seatedMod}; game query jobs {JobsOf(detector.EntityId).jobs - seatedJobs} (the HUD's own) in 32 s"
            );
        else
            Check(
                "seated: mod scans next to the game's",
                MySession.Static.ControlledEntity == cockpit && Stat("ownScans") - seatedMod >= 2,
                $"mod scans {Stat("ownScans") - seatedMod}, game query jobs {JobsOf(detector.EntityId).jobs - seatedJobs} (the HUD's own) in 32 s"
            );
        cockpit.RemovePilot();

        var kept = GpsLines(detector);
        property.SetValue(detector, 3f);
        yield return null;
        var trimmed = GpsLines(detector);
        Check(
            "trim to 3",
            trimmed.SequenceEqual(kept.Skip(Math.Max(0, kept.Count - 3)))
                && Stored(detector) == "3",
            $"{kept.Count} lines -> {trimmed.Count}, the newest kept, stored {Stored(detector)}"
        );

        property.SetValue(detector, 0f);
        yield return null;
        Check(
            "off",
            GpsLines(detector).Count == 0 && Stored(detector) == null,
            $"{GpsLines(detector).Count} lines, stored {Stored(detector) ?? "nothing"}"
        );
        grid.Close();
    }

    // The cost per scan of a 250 m detector with 100 lines, for BenchSeconds
    private static IEnumerable Bench(MyOreDetector detector, ITerminalProperty<float> property)
    {
        var before = ModStats();
        var start = Clock.Elapsed.TotalSeconds;
        property.SetValue(detector, 100f);
        foreach (var _ in Wait(BenchSeconds))
            yield return null;
        var seconds = Clock.Elapsed.TotalSeconds - start;
        var after = ModStats();
        var scans = after["ownScans"] - before["ownScans"];
        var queries = after["pluginQueries"] - before["pluginQueries"];
        // The mod's own scans time themselves; the plugin serves only from the game's HUD scan,
        // which doesn't run here
        var ms = after["scanMs"] - before["scanMs"];
        var count = scans;
        File.WriteAllText(
            Path.Combine(Dir, "cost.tsv"),
            "source\tscans\tworker_ms\tms_per_scan\tms_per_s\tlines\n"
                + $"{Expect}\t{count}\t{ms:F1}\t{(count == 0 ? 0 : ms / count):F2}\t{ms / seconds:F2}\t{GpsLines(detector).Count}\n"
        );
        Check(
            "bench",
            count >= BenchSeconds / 12 && queries == 0,
            $"{count} scans by the mod in {F(seconds)} s, {ms / Math.Max(1, count):F2} ms worker CPU each, {ms / seconds:F2} ms per second"
        );
    }

    #endregion

    #region Multiplayer

    // Dedicated server: builds detectors A (5 lines, set here), B and C (owned by someone else)
    // at ORE_PROBE_SPOT once a player is in, then follows what the client does to B and C
    private static IEnumerator ServerScript()
    {
        Log("world ready (server)");
        for (
            var frame = 0;
            !MySession
                .Static.Players.GetOnlinePlayers()
                .Any(p => p.Character != null && !p.Character.IsDead);
            frame++
        )
        {
            if (frame > 60 * 900)
                throw new Exception("no player joined in 15 minutes");
            yield return null;
        }
        Log("player in world");

        var stats = ModStats();
        var plugin = OreModData() != null;
        Check(
            "server: mod and plugin",
            stats != null
                && (
                    Expect == "plugin"
                        ? plugin && stats["plugin"] == 1
                        : !plugin && stats["plugin"] == 0
                ),
            $"expected {Expect}, stats {(stats == null ? "none" : "answered")}, Performance OreModData {(plugin ? "loaded" : "not loaded")}"
        );

        var spot = Spot(out var up);
        var side = Vector3D.CalculatePerpendicularVector(up);
        var other = MySession.Static.Players.CreateNewIdentity("OreGpsOther").IdentityId;
        var player = MySession.Static.Players.GetOnlinePlayers().First().Identity.IdentityId;
        var a = Spawn(
            "OreGpsA",
            spot + up * 6,
            up,
            player,
            MyOwnershipShareModeEnum.All,
            150f,
            ReaderScript
        );
        var b = Spawn(
            "OreGpsB",
            spot + up * 6 + side * 12,
            up,
            0,
            MyOwnershipShareModeEnum.All,
            150f
        );
        var c = Spawn(
            "OreGpsC",
            spot + up * 6 + side * 24,
            up,
            other,
            MyOwnershipShareModeEnum.None,
            150f
        );
        foreach (var _ in Wait(2))
            yield return null;
        var da = Detector(a);
        var db = Detector(b);
        var dc = Detector(c);
        var before = ModStats();
        Property(da).SetValue(da, 5f);
        Log("grids ready");

        var lines = new List<string>();
        for (var frame = 0; frame < 60 * 30 && (lines = GpsLines(da)).Count == 0; frame++)
            yield return null;
        Check("server A lines", lines.Count is >= 1 and <= 5, $"{lines.Count} lines on the server");

        var read = new List<string>();
        foreach (var _ in WaitForPbCopy(a, da, read))
            yield return null;
        Check(
            "PB reads the lines",
            read.Count != 0 && read.SequenceEqual(GpsLines(da)),
            $"the script copied {read.Count} GPS lines of {GpsLines(da).Count}"
        );

        for (var frame = 0; Property(db).GetValue(db) != 4f; frame++)
        {
            if (frame > 60 * 600)
                throw new Exception("B never got 4 lines from the client");
            yield return null;
        }
        Check("server took the client's B=4", Stored(db) == "4", $"stored {Stored(db)}");
        for (var frame = 0; Property(db).GetValue(db) != 0f; frame++)
        {
            if (frame > 60 * 300)
                throw new Exception("B never went back to 0");
            yield return null;
        }
        Check("server took the client's B=0", true, "");
        Check(
            "server refused C",
            Property(dc).GetValue(dc) == 0f && GpsLines(dc).Count == 0 && Stored(dc) == null,
            $"C {Property(dc).GetValue(dc)}"
        );

        var after = ModStats();
        double Delta(string name) => after[name] - before[name];
        var jobs = JobsOf(da.EntityId).jobs + JobsOf(db.EntityId).jobs;
        if (Expect == "plugin")
            Check(
                "server: plugin refused, mod scanned",
                Delta("ownScans") >= 2
                    && Delta("pluginQueries") == 0
                    && Delta("pluginRefusals") >= 2
                    && PluginCounter("FromScan") == 0
                    && jobs == 0,
                $"mod scans {Delta("ownScans")}, plugin queries {Delta("pluginQueries")}, refused {Delta("pluginRefusals")}; from the game's scan {PluginCounter("FromScan")}; game query jobs {jobs}"
            );
        else
            Check(
                "server: mod scanned, no game query",
                Delta("ownScans") >= 2 && Delta("pluginQueries") == 0 && jobs == 0,
                $"mod scans {Delta("ownScans")}, {Delta("cellsRead")} cells, {F(Delta("scanMs"))} ms; game query jobs {jobs}"
            );
    }

    // Client of the dedicated server: goes to the spot and checks the synced lines and slider
    private static IEnumerator ClientScript()
    {
        Log("world ready (client)");
        WatchClipboard();
        for (
            var frame = 0;
            MySession.Static.LocalCharacter == null || MySession.Static.LocalCharacter.IsDead;
            frame++
        )
        {
            if (frame > 60 * 900)
                throw new Exception("no character in 15 minutes");
            yield return null;
        }

        var spot = Spot(out var up);
        MyOreDetector da = null,
            db = null,
            dc = null;
        for (var frame = 0; da == null || db == null || dc == null; frame++)
        {
            if (frame % 600 == 0)
                MyMultiplayer.TeleportControlledEntity(
                    spot + up * 8 - Vector3D.CalculatePerpendicularVector(up) * 15
                );
            if (frame > 60 * 600)
                throw new Exception("the detector grids never showed up");
            var grids = MyEntities.GetEntities().OfType<MyCubeGrid>().ToList();
            MyOreDetector Find(string name) =>
                grids
                    .FirstOrDefault(g => g.DisplayName == name)
                    ?.GetFatBlocks()
                    .OfType<MyOreDetector>()
                    .FirstOrDefault();
            da = Find("OreGpsA");
            db = Find("OreGpsB");
            dc = Find("OreGpsC");
            yield return null;
        }
        Log("grids visible");

        var lines = new List<string>();
        for (var frame = 0; frame < 60 * 60 && (lines = GpsLines(da)).Count == 0; frame++)
            yield return null;
        Check(
            "client sees A",
            Property(da).GetValue(da) == 5f && lines.Count is >= 1 and <= 5,
            $"A {Property(da).GetValue(da)}, {lines.Count} lines; first {lines.FirstOrDefault()}"
        );
        var control = Control(PropertyId);
        Check(
            "slider shown",
            control != null && control.IsVisible(da) && Control(CopyId)?.IsVisible(da) == true,
            $"slider {(control == null ? "missing" : "visible " + control.IsVisible(da))}, button {Control(CopyId)?.IsVisible(da)}"
        );

        var copied = PressCopy(da);
        Check(
            "client copy button",
            copied != null
                && copied.Split('\n').Where(l => l.Length != 0).SequenceEqual(GpsLines(da)),
            $"{copied?.Split('\n').Count(l => l.Length != 0) ?? 0} lines to the clipboard, {GpsLines(da).Count} shown"
        );

        Property(db).SetValue(db, 4f);
        for (var frame = 0; frame < 60 * 60 && (lines = GpsLines(db)).Count == 0; frame++)
            yield return null;
        Check("client set B", lines.Count is >= 1 and <= 4, $"{lines.Count} lines");

        Property(dc).SetValue(dc, 4f);
        foreach (var _ in Wait(15))
            yield return null;
        Check(
            "client refused C",
            Property(dc).GetValue(dc) == 0f && GpsLines(dc).Count == 0,
            $"C {Property(dc).GetValue(dc)}, {GpsLines(dc).Count} lines"
        );

        Property(db).SetValue(db, 0f);
        for (var frame = 0; frame < 60 * 15 && GpsLines(db).Count != 0; frame++)
            yield return null;
        Check("client cleared B", GpsLines(db).Count == 0, $"{GpsLines(db).Count} lines");

        var stats = ModStats();
        Check(
            "client doesn't scan",
            stats != null && stats["ownScans"] == 0 && stats["plugin"] == 0 && OreModData() == null,
            $"mod scans {stats?["ownScans"]}, Performance {(OreModData() == null ? "not loaded" : "loaded")}"
        );
        // The server checks B=0 before it stops
        foreach (var _ in Wait(10))
            yield return null;
    }

    #endregion
}
