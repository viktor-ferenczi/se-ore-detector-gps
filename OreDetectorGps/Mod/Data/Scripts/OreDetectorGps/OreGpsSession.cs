using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Sandbox.Definitions;
using Sandbox.Game.EntityComponents;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces.Terminal;
using VRage.Game.Components;
using VRage.Utils;
using VRageMath;

namespace OreDetectorGps
{
    // Ore detectors list the positions of the ores they found as GPS lines.
    //
    // Each ore detector gets an "Ore GPS lines" slider and terminal property, 0 to 100, 0 by
    // default. With N above 0 the server scans the detector's range every 10 seconds, give or
    // take one, and keeps the N latest unique ore positions as GPS lines in the block's custom
    // info, the second half of its detailed info. Scripts read them from CustomInfo; a player
    // copies them with the "Copy ore GPS" button and pastes them into the GPS screen.
    //
    // The server, or the host of an offline or hosted game, scans for every detector with N above
    // 0 while it works, whether anybody is near or not. The scan runs on a worker thread. With
    // the Performance plugin present and its OreDetectorModData option on, the plugin serves the
    // ores instead, from the game's own ore detector scan where that runs, so the mod reads no
    // voxels itself.
    //
    // The custom info is not synced, every game builds its own: the server sends N and the lines
    // to the clients, and the clients send their slider changes to the server, which takes them
    // only from players with access to the block. N is saved in the block's mod storage.
    [MySessionComponentDescriptor(MyUpdateOrder.BeforeSimulation)]
    public class OreGpsSession : MySessionComponentBase
    {
        public static OreGpsSession Instance;

        public const string PropertyId = "OreGpsLines";
        public const string CopyId = "CopyOreGps";

        private const ushort Channel = 26660;

        // Mod messages shared with the Performance plugin (OreModData there), and the test probe
        private const long PluginRequestId = 266616070001L;
        private const long PluginApiId = 266616070002L;
        private const long StatsId = 266616070003L;

        // Key of N in the block's mod storage, registered in EntityComponents.sbc
        private static readonly Guid StorageKey = new Guid("D4B1EA1D-7CA2-4F6B-8E65-7943BEFAB2C7");

        private const double PeriodSeconds = 10.0;
        private const double JitterSeconds = 1.0;

        private sealed class Detector
        {
            public IMyOreDetector Block;
            public int Count;
            public string Text = "";

            // Server only
            public OreGpsList List;
            public double NextScan;
            public bool Busy;
        }

        private readonly Dictionary<long, Detector> detectors = new Dictionary<long, Detector>();
        private readonly Random random = new Random();
        private bool isServer;
        private int tick;

        private IMyTerminalControlSlider slider;
        private IMyTerminalControlButton copyButton;

        // The Performance plugin's query function, see OreModData there
        private Func<long, Action<long, int, int, int, int, string, Vector3D>, Action, bool> plugin;
        private Action<
            Func<long, Action<long, int, int, int, int, string, Vector3D>, Action, bool>
        > pluginSetter;

        // For the tests and the cost measurement
        private long ownScans;
        private long pluginQueries;
        private long pluginRefusals;
        private long scanTicks;
        private long cellsRead;

        public override void LoadData()
        {
            Instance = this;
            isServer = MyAPIGateway.Multiplayer.IsServer;
            MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(Channel, OnMessage);
            MyAPIGateway.Utilities.RegisterMessageHandler(StatsId, OnStats);
            if (!isServer)
                return;

            // Whichever of the plugin and the mod registers first, the other one completes the
            // handshake
            MyAPIGateway.Utilities.RegisterMessageHandler(PluginApiId, OnPluginApi);
            pluginSetter = SetPlugin;
            MyAPIGateway.Utilities.SendModMessage(PluginRequestId, pluginSetter);
        }

        protected override void UnloadData()
        {
            MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(Channel, OnMessage);
            MyAPIGateway.Utilities.UnregisterMessageHandler(StatsId, OnStats);
            MyAPIGateway.Utilities.UnregisterMessageHandler(PluginApiId, OnPluginApi);

            // The game keeps terminal controls across worlds
            if (slider != null)
                MyAPIGateway.TerminalControls.RemoveControl<IMyOreDetector>(slider);
            if (copyButton != null)
                MyAPIGateway.TerminalControls.RemoveControl<IMyOreDetector>(copyButton);

            detectors.Clear();
            plugin = null;
            OreScan.Unload();
            Instance = null;
        }

        #region Plugin

        private void OnPluginApi(object payload)
        {
            var api =
                payload
                as Func<long, Action<long, int, int, int, int, string, Vector3D>, Action, bool>;
            if (api != null)
                SetPlugin(api);
        }

        private void SetPlugin(
            Func<long, Action<long, int, int, int, int, string, Vector3D>, Action, bool> api
        )
        {
            if (plugin == null)
                MyLog.Default.WriteLineAndConsole(
                    "Ore Detector GPS to Script: the Performance plugin serves the ore deposits"
                );
            plugin = api;
        }

        private void OnStats(object payload)
        {
            var reply = payload as Action<string>;
            if (reply == null)
                return;

            reply(
                string.Format(
                    "plugin={0};ownScans={1};pluginQueries={2};pluginRefusals={3};scanMs={4:F3};cellsRead={5};detectors={6}",
                    plugin != null ? 1 : 0,
                    ownScans,
                    pluginQueries,
                    pluginRefusals,
                    scanTicks * 1000.0 / Stopwatch.Frequency,
                    cellsRead,
                    detectors.Count
                )
            );
        }

        #endregion

        #region Blocks

        public void Added(IMyOreDetector block)
        {
            CreateControls();

            Detector detector;
            if (!detectors.TryGetValue(block.EntityId, out detector))
            {
                detector = new Detector();
                detectors[block.EntityId] = detector;
            }

            detector.Block = block;
            block.AppendingCustomInfo += AppendCustomInfo;

            if (isServer)
            {
                var count = ReadCount(block);
                if (count > 0)
                    Apply(detector, count);
            }
            else if (detector.Count == 0)
            {
                // The mod storage comes with the grid, the lines from the server
                detector.Count = ReadCount(block);
                if (detector.Count != 0)
                    Send(new Message { Kind = MessageKind.Hello, EntityId = block.EntityId });
            }
        }

        public void Removed(IMyOreDetector block)
        {
            block.AppendingCustomInfo -= AppendCustomInfo;
            detectors.Remove(block.EntityId);
        }

        private Detector Get(IMyTerminalBlock block)
        {
            Detector detector;
            return detectors.TryGetValue(block.EntityId, out detector) ? detector : null;
        }

        private int GetCount(IMyTerminalBlock block)
        {
            var detector = Get(block);
            return detector == null ? 0 : detector.Count;
        }

        private string GetText(IMyTerminalBlock block)
        {
            var detector = Get(block);
            return detector == null ? "" : detector.Text;
        }

        private void SetCount(IMyTerminalBlock block, float value)
        {
            var detector = Get(block);
            var count = OreGpsList.Clamp((int)Math.Round(value));
            if (detector == null || count == detector.Count)
                return;

            if (isServer)
            {
                Apply(detector, count);
                return;
            }

            // The server confirms or puts it back
            detector.Count = count;
            Send(
                new Message
                {
                    Kind = MessageKind.Set,
                    EntityId = block.EntityId,
                    Count = count,
                }
            );
        }

        // Server only
        private void Apply(Detector detector, int count)
        {
            detector.Count = count;
            WriteCount(detector.Block, count);
            if (count == 0)
            {
                detector.List = null;
                detector.Text = "";
            }
            else if (detector.List == null)
            {
                detector.List = new OreGpsList(count);
                detector.NextScan = 0;
            }
            else if (detector.List.SetCapacity(count))
            {
                detector.Text = detector.List.Text();
            }

            Changed(detector);
        }

        private static int ReadCount(IMyOreDetector block)
        {
            string value;
            int count;
            if (
                block.Storage == null
                || !block.Storage.TryGetValue(StorageKey, out value)
                || !int.TryParse(value, out count)
            )
                return 0;

            return OreGpsList.Clamp(count);
        }

        private static void WriteCount(IMyOreDetector block, int count)
        {
            if (count == 0)
            {
                if (block.Storage != null)
                    block.Storage.RemoveValue(StorageKey);
                return;
            }

            if (block.Storage == null)
                block.Storage = new MyModStorageComponent();

            block.Storage.SetValue(StorageKey, count.ToString());
        }

        private void AppendCustomInfo(IMyTerminalBlock block, StringBuilder text)
        {
            var lines = GetText(block);
            if (lines.Length != 0)
                text.Append("Ore GPS:\n").Append(lines);
        }

        // Shows the new state here and sends it to the clients
        private void Changed(Detector detector)
        {
            Refresh(detector.Block);
            if (MyAPIGateway.Multiplayer.MultiplayerActive)
                Send(State(detector.Block.EntityId, detector));
        }

        private static void Refresh(IMyOreDetector block)
        {
            if (block == null || block.Closed)
                return;

            block.RefreshCustomInfo();
            block.SetDetailedInfoDirty();
        }

        #endregion

        #region Controls

        private void CreateControls()
        {
            if (slider != null)
                return;

            var controls = MyAPIGateway.TerminalControls;
            slider = controls.CreateControl<IMyTerminalControlSlider, IMyOreDetector>(PropertyId);
            slider.Title = MyStringId.GetOrCompute("Ore GPS lines");
            slider.Tooltip = MyStringId.GetOrCompute(
                "Lists the positions of the ores found as GPS lines in the detailed info, the latest this many. Scripts read them from CustomInfo. Updated every 10 seconds. 0 turns it off."
            );
            slider.SetLimits(0f, OreGpsList.MaxCapacity);
            slider.Getter = block => GetCount(block);
            slider.Setter = SetCount;
            slider.Writer = (block, text) => text.Append(GetCount(block));
            slider.SupportsMultipleBlocks = true;
            controls.AddControl<IMyOreDetector>(slider);

            copyButton = controls.CreateControl<IMyTerminalControlButton, IMyOreDetector>(CopyId);
            copyButton.Title = MyStringId.GetOrCompute("Copy ore GPS");
            copyButton.Tooltip = MyStringId.GetOrCompute(
                "Copies the ore GPS lines to the clipboard. \"From clipboard\" in the GPS screen adds them all."
            );
            copyButton.Enabled = block => GetText(block).Length != 0;
            copyButton.Action = Copy;
            copyButton.SupportsMultipleBlocks = false;
            controls.AddControl<IMyOreDetector>(copyButton);
        }

        // As the GPS screen's own copy button does (MyGps.ToClipboard)
        private void Copy(IMyTerminalBlock block)
        {
            var text = GetText(block);
            if (text.Length == 0)
                return;

            MyClipboardHelper.SetClipboard(text);
            MyAPIGateway.Utilities.ShowNotification(
                "Copied the ore GPS lines, paste them in the GPS screen",
                3000
            );
        }

        #endregion

        #region Scans

        public override void UpdateBeforeSimulation()
        {
            if (!isServer || ++tick % 10 != 0)
                return;

            var now = MyAPIGateway.Session.ElapsedPlayTime.TotalSeconds;
            foreach (var pair in detectors)
            {
                var detector = pair.Value;
                if (
                    detector.Count == 0
                    || detector.Busy
                    || now < detector.NextScan
                    || detector.Block == null
                )
                    continue;

                detector.NextScan =
                    now + PeriodSeconds + (random.NextDouble() * 2.0 - 1.0) * JitterSeconds;
                if (!detector.Block.IsWorking)
                    continue;

                try
                {
                    Scan(pair.Key, detector);
                }
                catch (Exception e)
                {
                    detector.Busy = false;
                    MyLog.Default.WriteLineAndConsole(
                        "Ore Detector GPS to Script: scan failed: " + e
                    );
                }
            }
        }

        private void Scan(long entityId, Detector detector)
        {
            detector.Busy = true;
            if (plugin != null)
            {
                var found = new List<FoundOre>();
                bool started;
                try
                {
                    started = plugin(
                        entityId,
                        (voxelMap, x, y, z, material, ore, position) =>
                            found.Add(
                                new FoundOre
                                {
                                    Key = new OreKey(voxelMap, x, y, z, material),
                                    Ore = ore,
                                    Position = position,
                                }
                            ),
                        () => Finish(entityId, found)
                    );
                }
                catch (Exception e)
                {
                    MyLog.Default.WriteLineAndConsole(
                        "Ore Detector GPS to Script: the Performance plugin failed, scanning without it: "
                            + e
                    );
                    plugin = null;
                    started = false;
                }

                if (started)
                {
                    pluginQueries++;
                    return;
                }

                pluginRefusals++;
            }

            var block = detector.Block;
            var scan = new OreScan(block.GetPosition(), Radius(block));
            if (scan.Empty)
            {
                Finish(entityId, scan.Found);
                return;
            }

            ownScans++;
            MyAPIGateway.Parallel.Start(
                scan.Run,
                () =>
                {
                    scanTicks += scan.Ticks;
                    cellsRead += scan.CellsRead;
                    Finish(entityId, scan.Found);
                }
            );
        }

        // The detection radius: Range is in percent of the definition's maximum
        private static double Radius(IMyOreDetector block)
        {
            var definition = block.SlimBlock.BlockDefinition as MyOreDetectorDefinition;
            return definition == null ? 0 : block.Range * 0.01 * definition.MaximumRange;
        }

        // On the main thread, once per scan
        private void Finish(long entityId, List<FoundOre> found)
        {
            Detector detector;
            if (Instance != this || !detectors.TryGetValue(entityId, out detector))
                return;

            detector.Busy = false;
            if (detector.List == null)
                return;

            var changed = false;
            foreach (var ore in found)
                changed |= detector.List.Add(
                    ore.Key,
                    ore.Ore,
                    ore.Position.X,
                    ore.Position.Y,
                    ore.Position.Z
                );

            if (!changed)
                return;

            detector.Text = detector.List.Text();
            Changed(detector);
        }

        #endregion

        #region Messages

        private static Message State(long entityId, Detector detector)
        {
            return new Message
            {
                Kind = MessageKind.State,
                EntityId = entityId,
                Count = detector == null ? 0 : detector.Count,
                Text = detector == null ? "" : detector.Text,
            };
        }

        private void Send(Message message, ulong recipient = 0)
        {
            var multiplayer = MyAPIGateway.Multiplayer;
            if (!multiplayer.MultiplayerActive)
                return;

            var data = MyAPIGateway.Utilities.SerializeToBinary(message);
            if (!isServer)
                multiplayer.SendMessageToServer(Channel, data);
            else if (recipient != 0)
                multiplayer.SendMessageTo(Channel, data, recipient);
            else
                multiplayer.SendMessageToOthers(Channel, data);
        }

        private void OnMessage(ushort channel, byte[] data, ulong sender, bool fromServer)
        {
            Message message;
            try
            {
                message = MyAPIGateway.Utilities.SerializeFromBinary<Message>(data);
            }
            catch (Exception)
            {
                return;
            }

            if (message == null)
                return;

            if (isServer)
                OnServerMessage(message, sender);
            else if (fromServer && message.Kind == MessageKind.State)
                OnState(message);
        }

        private void OnServerMessage(Message message, ulong sender)
        {
            Detector detector;
            switch (message.Kind)
            {
                case MessageKind.Hello:
                    detectors.TryGetValue(message.EntityId, out detector);
                    Send(State(message.EntityId, detector), sender);
                    break;

                case MessageKind.Set:
                    var identityId = MyAPIGateway.Players.TryGetIdentityId(sender);
                    if (
                        detectors.TryGetValue(message.EntityId, out detector)
                        && detector.Block != null
                        && identityId != 0
                        && detector.Block.HasPlayerAccess(identityId)
                    )
                    {
                        var count = OreGpsList.Clamp(message.Count);
                        if (count != detector.Count)
                            Apply(detector, count);
                    }
                    else
                    {
                        // Puts the client's slider back
                        Send(State(message.EntityId, detector), sender);
                    }

                    break;
            }
        }

        private void OnState(Message message)
        {
            Detector detector;
            if (!detectors.TryGetValue(message.EntityId, out detector))
            {
                detector = new Detector();
                detectors[message.EntityId] = detector;
            }

            detector.Count = OreGpsList.Clamp(message.Count);
            detector.Text = detector.Count == 0 ? "" : message.Text ?? "";
            Refresh(detector.Block);
        }

        #endregion
    }
}
