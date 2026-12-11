# Ore Detector GPS to Script

A Space Engineers mod: ore detectors list the ores they found as GPS lines in their detailed
info (`CustomInfo`), so programmable block scripts can read them and players can copy them into
the GPS screen. The player-facing description, with a script example, is in
[SteamDescription.txt](SteamDescription.txt).

## How it works

- `OreGpsSession.cs`: the **Ore GPS lines** slider (the `OreGpsLines` terminal property, 0 to 100,
  default 0) and the **Copy ore GPS** button, the mod storage of N, the network messages, and the
  scan of each detector with N above 0 every 10 ± 1 seconds on the server (or the host).
- `OreScan.cs`: the scan itself, on a worker thread. It is the game's ore detector query
  (`MyDepositQuery`) reading only the 32 m cells within the detection sphere, with the voxel
  map's rotation, as the Performance plugin's range fix does (SE-1607).
- `OreGpsList.cs`: the latest unique positions (per voxel map, 32 m cell and ore) as GPS lines.
- `OreDetectorLogic.cs`: hooks every ore detector up to the session component.

The server keeps the lines and sends them to the clients; the clients send slider changes to the
server, which takes them only from players with access to the block. Clients never scan.

### With the Performance plugin

The game scans for an ore detector itself (for the HUD markers) only where a local player
controls its grid: offline, or on the host while sitting in that grid. There the
[Performance](https://github.com/viktor-ferenczi/se-performance-improvements) client plugin, with
its `FixOreDetector` option on (its default), gives the mod that scan's ores, so the voxels are
read only once. They meet through the mod API's message handlers
(`MyAPIGateway.Utilities.SendModMessage`), with delegates of whitelisted types only:

- the mod sends `Action<Func<...>>` on id `266616070001`, the plugin answers with its query
  function; the plugin also sends that function on `266616070002` when it starts, in case the mod
  asked first;
- the query function takes the detector's entity id, a callback per ore (voxel map id, cell,
  material index, ore name, world position) and a done callback, and returns whether it served
  the query. When it returns false, which is always the case on a dedicated server, the mod
  scans by itself.

Mod message `266616070003` with an `Action<string>` returns the mod's counters (scans, plugin
queries, scan time); the tests use it.

## Building

The project was created from [se-mod-template](https://github.com/viktor-ferenczi/se-mod-template).
Run `setup.py` once to point `Directory.Build.props.user` at your game folder, then build with
`dotnet build`. The build only checks the scripts against the game's mod assemblies; the game
compiles them itself (with its whitelist) and loads the `OreDetectorGps/Mod` folder, which the
build links into the game's local mods folder.

## Test

`tests/rig.py` loads a world with Earth (such as "Automatic Ore Pickup Test") with this working
copy of the mod and the probe plugin in `tests/probe-plugin`, which prints PASS or FAIL lines:

```bash
ORE_SLOT=<slot> uv run --no-project --with httpx python3 tests/rig.py offline <world> [--perf <Performance checkout>]
ORE_SLOT=<slot> uv run --no-project --with httpx python3 tests/rig.py ds <world> [--perf <Performance checkout>]
ORE_SLOT=<slot> uv run --no-project --with httpx python3 tests/rig.py offline <world> --bench 120
```

`offline` is a headless Pulsar client playing alone; `ds` is an isolated Magnetar server with a
client that has no Performance plugin. `--perf` adds the Performance plugin with its default
options (to the server in `ds`). `--bench` measures the worker CPU of a 250 m detector's scans.
It needs the CometWorks workspace (`testing/parallel-test-work` for the slot, the Remote and
Direct Transport checkouts, and `local-world-mods` from CometWorks/worlds); see the docstring of
`tests/rig.py`.

## License

MIT, see [LICENSE](LICENSE).
