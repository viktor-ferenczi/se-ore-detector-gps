"""Ore Detector GPS to Script in game: loads a world with Earth with this working copy of the mod
and the probe in probe-plugin, and prints the probe's PASS and FAIL lines.

    ORE_SLOT=<slot> uv run --no-project --with httpx python3 tests/rig.py offline <world> [--perf DIR]
    ORE_SLOT=<slot> uv run --no-project --with httpx python3 tests/rig.py ds <world> [--perf DIR]
    ORE_SLOT=<slot> uv run --no-project --with httpx python3 tests/rig.py offline <world> --bench 120

offline  a headless Pulsar client loads the world as a single player game
ds       an isolated Magnetar server with DirectTransport, and the same client joining it with no
         Performance plugin (a vanilla client but for the test plugins)
--perf   a Performance plugin checkout (client plugin offline, server plugin on the server),
         with its default options; without it, no Performance at all
--bench  seconds of the cost measurement instead of the checks: a 250 m detector with 100
         lines, the worker CPU of the mod's scans goes to cost.tsv
--cpus   pins the client (offline) to these CPUs, e.g. 0-11
--spot   one of the Earth spots earth0..earth5 of the Performance ore detector rig (earth1)

The mod gets the made-up Workshop id 2666000001 and is copied into the Mods folders as
2666000001.sbm: the Remote plugin's LocalWorldModsPatch loads it on the client, the
local-world-mods test plugin of CometWorks/worlds on the server. Needs the Remote and
DirectTransport checkouts of the workspace and a world with Earth, such as the
"Automatic Ore Pickup Test" world. Slot rules: testing/parallel-test-work/README.md in the
workspace. Results go to ~/.se-test/<task>-results/<tag>.

Environment, for hosts laid out differently: SE_WORKSPACE (~/ws/se), REMOTE_REPO, MAGNETAR
(~/.config/Magnetar), PULSAR_TEMPLATE (~/.config/Pulsar), GAME_CFG (the SpaceEngineers.cfg new
clients start from), BIN64 (the game's Bin64, passed to Pulsar), DS64 and DS_CFG (the dedicated
server's files and config).
"""

import argparse
import os
import re
import shutil
import signal
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
HOME = Path.home()
WORKSPACE = Path(os.environ.get("SE_WORKSPACE", HOME / "ws/se"))
REMOTE = Path(os.environ.get("REMOTE_REPO", WORKSPACE / "se1/plugins/remote"))
DIRECT_TRANSPORT = WORKSPACE / "se1/direct-transport"
LOCAL_WORLD_MODS = WORKSPACE / "se1/worlds/octahedron/plugin/tests/local-world-mods"
MAGNETAR = Path(os.environ.get("MAGNETAR", HOME / ".config/Magnetar"))
# PULSAR_TEMPLATE: the Pulsar folder new client folders are made from (~/.config/Pulsar)
DS64 = Path(
    os.environ.get(
        "DS64",
        HOME
        / ".steam/steam/steamapps/common/SpaceEngineersDedicatedServer/DedicatedServer64",
    )
)
DS_CFG = Path(
    os.environ.get(
        "DS_CFG", HOME / ".config/SpaceEngineersDedicated/SpaceEngineers-Dedicated.cfg"
    )
)
SLOT = int(os.environ["ORE_SLOT"])
TASK = (HOME / f".se-test/slots/{SLOT}/owner").read_text().strip()
PULSAR = HOME / f".se-test/{TASK}-c0"
APPDATA = HOME / f".se-test/{TASK}-c0-data"
CLIENT_PROBE = APPDATA / "probe"
DS_ROOT = HOME / f".se-test/{TASK}-ds0"
DS_CONFIG = DS_ROOT / "magnetar"
DS_DATA = DS_ROOT / "data"
SERVER_PROBE = DS_ROOT / "probe"
REMOTE_PORT = 25000 + 10 * SLOT
DS_PORT = 28000 + 10 * SLOT
CLIENT_ID = 76561199500010000 + 10 * SLOT
RUN_TEST = WORKSPACE / "testing/parallel-test-work/run-test.sh"
RUN_BENCH = WORKSPACE / "testing/parallel-test-work/run-bench.sh"

MOD_ID = 2666000001
PERFORMANCE_CLIENT_ID = "viktor-ferenczi/se-performance-improvements"
PERFORMANCE_SERVER_ID = "454B0F55-C727-4DAB-B1A9-5AE6050A0932"


def register_source(sources: Path, name: str, folder: Path, file: str) -> None:
    tree = ET.parse(sources)
    local = tree.getroot().find("LocalPluginSources")
    if local is None:
        local = ET.SubElement(tree.getroot(), "LocalPluginSources")
    # Another entry with the same manifest would load that folder's copy instead
    for plugin in local.findall("LocalPlugin"):
        if plugin.findtext("Name") == name or plugin.findtext("File") == file:
            local.remove(plugin)
    plugin = ET.SubElement(local, "LocalPlugin")
    for tag, value in (
        ("Name", name),
        ("Folder", str(folder)),
        ("File", file),
        ("Enabled", "true"),
    ):
        ET.SubElement(plugin, tag).text = value
    tree.write(sources, encoding="utf-8", xml_declaration=True)


def profile(ids: list[str]) -> str:
    folders = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for i in ids
    )
    return (
        '<?xml version="1.0" encoding="utf-8"?>\n<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        f'xmlns:xsd="http://www.w3.org/2001/XMLSchema"><Name>Current</Name><GitHub /><DevFolder>{folders}</DevFolder>'
        "<Local /><Mods /></Profile>\n"
    )


def stage_mod(mods: Path) -> None:
    target = mods / f"{MOD_ID}.sbm"
    if target.is_symlink():
        target.unlink()
    shutil.rmtree(target, ignore_errors=True)
    mods.mkdir(parents=True, exist_ok=True)
    shutil.copytree(REPO / "OreDetectorGps/Mod", target)


def copy_world(world: Path, target: Path, online: bool) -> None:
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(world, target, ignore=shutil.ignore_patterns("Backup"))
    item = (
        f'<ModItem FriendlyName="Ore Detector GPS to Script"><Name>{MOD_ID}.sbm</Name>'
        f"<PublishedFileId>{MOD_ID}</PublishedFileId><PublishedServiceName>Steam</PublishedServiceName></ModItem>"
    )
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        text = path.read_text(encoding="utf-8")
        if "<Mods />" in text:
            text = text.replace("<Mods />", f"<Mods>{item}</Mods>", 1)
        else:
            text = text.replace("<Mods>", "<Mods>" + item, 1)
        if online:
            text = re.sub(
                r"<OnlineMode>\w+</OnlineMode>", "<OnlineMode>PUBLIC</OnlineMode>", text
            )
        path.write_text(text, encoding="utf-8")


def prepare_client(world: Path, perf: Path | None, mode: str) -> Path:
    if not (PULSAR / "Interim.bin").exists():
        subprocess.run(
            [
                str(WORKSPACE / "testing/pulsar-dev-instances/new-pulsar-instance.sh"),
                str(PULSAR),
                os.environ.get("PULSAR_TEMPLATE", str(HOME / ".config/Pulsar")),
            ],
            check=True,
            stdout=subprocess.DEVNULL,
        )
    # The edition's config folder: Legacy, or Interim in older Pulsar folders
    legacy = next(
        (
            PULSAR / n
            for n in ("Legacy", "Interim")
            if (PULSAR / n / "Sources").exists()
        ),
        PULSAR / "Legacy",
    )
    sources = legacy / "Sources/sources.xml"
    if not sources.exists():
        sources.parent.mkdir(parents=True, exist_ok=True)
        sources.write_text(
            '<?xml version="1.0" encoding="utf-8"?>\n<SourcesConfig><ShowWarning>false</ShowWarning>'
            "<LocalHubSources /><RemoteHubSources /><RemotePluginSources />"
            "<LocalPluginSources /><ModSources /></SourcesConfig>\n"
        )
    register_source(sources, "remote", REMOTE, "Remote.xml")
    register_source(sources, "oregps-probe", HERE / "probe-plugin", "OreGpsProbe.xml")
    ids = ["remote", "oregps-probe"]
    if mode == "ds":
        register_source(
            sources, "direct-transport", DIRECT_TRANSPORT, "DirectTransportClient.xml"
        )
        ids.append("direct-transport")
    if perf is not None:
        register_source(sources, "performance", perf, "PerformanceClient.xml")
        ids.append(PERFORMANCE_CLIENT_ID)
    (legacy / "Profiles").mkdir(exist_ok=True)
    (legacy / "Profiles/Current.xml").write_text(profile(ids))

    (APPDATA / "Storage").mkdir(parents=True, exist_ok=True)
    (APPDATA / "Remote.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<PluginConfig xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema">\n  <Enabled>true</Enabled>\n  <ListenIP>127.0.0.1</ListenIP>\n'
        f"  <ListenPort>{REMOTE_PORT}</ListenPort>\n  <AdminPassword>SpaceEngineers</AdminPassword>\n</PluginConfig>\n"
    )
    # The Performance defaults
    (APPDATA / "Storage/Performance.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<Config></Config>\n'
    )
    game_cfg = APPDATA / "SpaceEngineers.cfg"
    if not game_cfg.exists():
        shutil.copy(
            os.environ.get(
                "GAME_CFG", HOME / ".config/SpaceEngineers/SpaceEngineers.cfg"
            ),
            game_cfg,
        )
    # No first-run screens (GDPR, welcome) over the game's message boxes
    text = game_cfg.read_text()
    for key, value in {
        "ExperimentalMode": "true",
        "FirstTimeRun": "False",
        "WelcomeScreenCurrentStatus": "1",
        "GDPRConsent": "False",
        "GDPRConsentSentUpdated": "True",
        "GoodBotHints": "False",
    }.items():
        text, count = re.subn(
            rf"(<Key>{key}</Key>\s*<Value>\s*<Value[^>]*>)[^<]*(</Value>)",
            lambda m: m.group(1) + value + m.group(2),
            text,
        )
        if not count:
            text = text.replace(
                "<dictionary>",
                f'<dictionary><item><Key>{key}</Key><Value><Value xsi:type="xsd:string">{value}</Value></Value></item>',
                1,
            )
    game_cfg.write_text(text)
    stage_mod(APPDATA / "Mods")

    target = APPDATA / "Saves/tests" / world.name
    copy_world(world, target, online=False)
    for old in APPDATA.glob("*.log"):
        old.unlink()
    shutil.rmtree(CLIENT_PROBE, ignore_errors=True)
    CLIENT_PROBE.mkdir(parents=True)
    return target


def prepare_server(world: Path, perf: Path | None) -> None:
    DS_CONFIG.mkdir(parents=True, exist_ok=True)
    if not (DS_CONFIG / "Sources").exists():
        shutil.copytree(MAGNETAR / "Magnetar/Sources", DS_CONFIG / "Sources")
        shutil.copy(MAGNETAR / "Magnetar/config.xml", DS_CONFIG / "config.xml")
    sources = DS_CONFIG / "Sources/sources.xml"
    register_source(sources, "oregps-probe", HERE / "probe-plugin", "OreGpsProbe.xml")
    register_source(
        sources, "direct-transport", DIRECT_TRANSPORT, "DirectTransportServer.xml"
    )
    register_source(sources, "local-world-mods", LOCAL_WORLD_MODS, "LocalWorldMods.xml")
    ids = ["direct-transport", "oregps-probe", "local-world-mods"]
    if perf is not None:
        register_source(sources, PERFORMANCE_SERVER_ID, perf, "PerformanceServer.xml")
        ids.append(PERFORMANCE_SERVER_ID)
    (DS_CONFIG / "Profiles").mkdir(exist_ok=True)
    (DS_CONFIG / "Profiles/Current.xml").write_text(profile(ids))

    target = DS_DATA / "Saves" / world.name
    copy_world(world, target, online=True)
    stage_mod(DS_DATA / "Mods")
    text = DS_CFG.read_text(encoding="utf-8")
    for tag, value in {
        "IP": "127.0.0.1",
        "ServerPort": DS_PORT,
        "SteamPort": 29000 + 10 * SLOT,
        "Administrators": f"<unsignedLong>{CLIENT_ID}</unsignedLong>",
        "ServerName": "Ore GPS mod rig",
        "WorldName": world.name,
        "PauseGameWhenEmpty": "false",
        "AutoRestartEnabled": "false",
        "IgnoreLastSession": "true",
        "RemoteApiEnabled": "false",
        "LoadWorld": target,
    }.items():
        text, count = re.subn(
            rf"<{tag}>.*?</{tag}>|<{tag} />",
            lambda _, t=tag, v=value: f"<{t}>{v}</{t}>",
            text,
            flags=re.S,
        )
        assert count == 1, tag
    DS_DATA.mkdir(parents=True, exist_ok=True)
    (DS_DATA / "SpaceEngineers-Dedicated.cfg").write_text(text, encoding="utf-8")
    # The Performance defaults
    (DS_DATA / "Performance.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<PerformanceConfig>\n</PerformanceConfig>\n'
    )
    for old in DS_DATA.glob("*.log"):
        old.unlink()
    shutil.rmtree(SERVER_PROBE, ignore_errors=True)
    SERVER_PROBE.mkdir(parents=True)


def has(probe: Path, text: str) -> bool:
    log = probe / "probe.log"
    return log.exists() and text in log.read_text(errors="replace")


def kill(process) -> None:
    try:
        os.killpg(process.pid, signal.SIGTERM)
        process.wait(90)
    except ProcessLookupError:
        pass
    except subprocess.TimeoutExpired:
        os.killpg(process.pid, signal.SIGKILL)


def client_launch(connect: bool) -> list[str]:
    launch = [
        str(PULSAR / "Interim.bin"),
        "-multiInstance", "-lazySteam", "-noprompt", "-noupdate", "-nosplash", "-stablelogs", "-sources",
        "--no-steam", "-appdata", str(APPDATA), "--quality", "minimal", "--resolution", "640x480",
        "--no-audio", "--headless", "--no-render", "--client-id", str(CLIENT_ID), "--client-name", "OreTester",
    ]  # fmt: skip
    if connect:
        launch += ["--connect", f"127.0.0.1:{DS_PORT}"]
    if "BIN64" in os.environ:
        launch += ["-bin64", os.environ["BIN64"]]
    return launch


def spawn(api, deadline: float) -> None:
    """Through the respawn screen: the first respawn option, then Respawn or Join"""
    attempt = 0
    while time.monotonic() < deadline:
        try:
            if api.get_character().get("state") not in (None, "dead"):
                return
        except Exception:  # noqa: BLE001 -- no character yet
            pass
        try:
            screens = api.list_screens()
            medical = next((s for s in screens if "Medical" in s.get("type", "")), None)
            if medical is not None:
                index = medical["index"]
                controls = api.get_controls(index, depth=10) or []
                table = next(
                    (
                        c["name"]
                        for c in controls
                        if c.get("type") == "MyGuiControlTable"
                        and c.get("properties", {}).get("rowsCount", 0) > 0
                    ),
                    None,
                )
                if table:
                    api.control_set(table, attempt % 2, screen=index)
                    attempt += 1
                for button in ("Respawn", "Join"):
                    try:
                        api.control_click(text=button, screen=index)
                        break
                    except Exception:  # noqa: BLE001 -- the other page of the screen
                        continue
        except Exception:  # noqa: BLE001 -- screens come and go while spawning
            pass
        time.sleep(3)


def run_offline(args, api_class, out: Path) -> bool:
    target = prepare_client(args.world, args.perf, "offline")
    launch = client_launch(connect=False)
    if args.cpus:
        launch = ["taskset", "-c", args.cpus, *launch]
    runner = RUN_BENCH if args.bench else RUN_TEST
    env = {
        **os.environ,
        "PULSAR_NO_RENDER": "true",
        "ORE_PROBE_DIR": str(CLIENT_PROBE),
        "ORE_PROBE_EXPECT": "plugin" if args.perf else "mod",
        "ORE_PROBE_SPOT": args.spot,
        "ORE_PROBE_BENCH": str(args.bench or 0),
    }
    client = subprocess.Popen(
        [str(runner), "se1", "5", "--", *launch], cwd=PULSAR, env=env,
        stdout=open(APPDATA / "launch.out", "w"), stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, start_new_session=True,
    )  # fmt: skip
    try:
        api = api_class(
            f"http://127.0.0.1:{REMOTE_PORT}",
            username="admin",
            password="SpaceEngineers",
        )
        # run-bench.sh may wait up to two hours for the machine
        deadline = time.monotonic() + 1800 + (7200 if args.bench else 0)
        while time.monotonic() < deadline and client.poll() is None:
            try:
                api.ping()
                break
            except Exception:  # noqa: BLE001
                time.sleep(2)
        try:
            api.load(str(target))
        except Exception:  # noqa: BLE001 -- the load outlives the HTTP timeout
            pass
        deadline = time.monotonic() + 2400
        while (
            not has(CLIENT_PROBE, "DONE")
            and time.monotonic() < deadline
            and client.poll() is None
        ):
            try:
                if (
                    not api.get_state().get("ready")
                    and api.get_focused_screen().get("type") == "MyGuiScreenMessageBox"
                ):
                    api.control_click("OK")
            except Exception:  # noqa: BLE001 -- no screen or no API yet
                pass
            time.sleep(5)
        return has(CLIENT_PROBE, "DONE")
    finally:
        kill(client)
        shutil.copytree(CLIENT_PROBE, out / "client", dirs_exist_ok=True)
        for log in APPDATA.glob("*.log"):
            shutil.copy(log, out / "client" / log.name)


def run_ds(args, api_class, out: Path) -> bool:
    prepare_server(args.world, args.perf)
    prepare_client(args.world, None, "ds")
    server = subprocess.Popen(
        [str(RUN_TEST), "se1", "5", "--", str(MAGNETAR / "MagnetarInterim.bin"), "-multiInstance", "-stableLogs",
         "-noimplicitmod", "-consent", "deny", "-config", str(DS_CONFIG), "-ds64", str(DS64), "-path", str(DS_DATA)],
        cwd=MAGNETAR,
        env={**os.environ, "SE_DIRECT_TRANSPORT": "1", "ORE_PROBE_DIR": str(SERVER_PROBE), "ORE_PROBE_SPOT": args.spot,
             "ORE_PROBE_EXPECT": "plugin" if args.perf else "mod"},
        stdout=open(DS_ROOT / "server.log", "w"), stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, start_new_session=True,
    )  # fmt: skip
    client = None
    try:
        deadline = time.monotonic() + 1800
        while (
            not has(SERVER_PROBE, "world ready")
            and time.monotonic() < deadline
            and server.poll() is None
        ):
            time.sleep(3)
        if not has(SERVER_PROBE, "world ready"):
            print(f"no 'world ready' from the server probe; see {DS_ROOT}/server.log")
            return False
        client = subprocess.Popen(
            [str(RUN_TEST), "se1", "4", "--", *client_launch(connect=True)],
            cwd=PULSAR,
            env={**os.environ, "PULSAR_NO_RENDER": "true", "ORE_PROBE_DIR": str(CLIENT_PROBE),
                 "ORE_PROBE_SPOT": args.spot, "ORE_PROBE_EXPECT": "mod", "SE_DIRECT_TRANSPORT": "1"},
            stdout=open(APPDATA / "launch.out", "w"), stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, start_new_session=True,
        )  # fmt: skip
        api = api_class(
            f"http://127.0.0.1:{REMOTE_PORT}",
            username="admin",
            password="SpaceEngineers",
        )
        deadline = time.monotonic() + 1800
        while (
            not has(CLIENT_PROBE, "world ready")
            and time.monotonic() < deadline
            and client.poll() is None
        ):
            time.sleep(3)
        spawn(api, time.monotonic() + 600)
        deadline = time.monotonic() + 1200
        while (
            not (has(CLIENT_PROBE, "DONE") and has(SERVER_PROBE, "DONE"))
            and time.monotonic() < deadline
        ):
            if server.poll() is not None or client.poll() is not None:
                break
            time.sleep(5)
        return has(CLIENT_PROBE, "DONE") and has(SERVER_PROBE, "DONE")
    finally:
        if client is not None:
            kill(client)
        kill(server)
        shutil.copytree(SERVER_PROBE, out / "server", dirs_exist_ok=True)
        shutil.copytree(CLIENT_PROBE, out / "client", dirs_exist_ok=True)
        for log in [
            *DS_DATA.glob("*.log"),
            DS_ROOT / "server.log",
            *DS_CONFIG.glob("info*.log"),
        ]:
            shutil.copy(log, out / "server" / log.name)
        for log in APPDATA.glob("*.log"):
            shutil.copy(log, out / "client" / log.name)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("mode", choices=("offline", "ds"))
    ap.add_argument("world", type=Path)
    ap.add_argument("--perf", type=Path)
    ap.add_argument("--bench", type=int)
    ap.add_argument("--cpus")
    ap.add_argument("--spot", default="earth1")
    ap.add_argument("--tag")
    args = ap.parse_args()
    args.world = args.world.resolve()
    if args.perf:
        args.perf = args.perf.resolve()
    sys.path.insert(0, str(REMOTE / "skills/se-remote"))
    from se_remote import RemoteAPI

    tag = args.tag or f"{args.mode}-{'plugin' if args.perf else 'mod'}"
    out = HOME / f".se-test/{TASK}-results/{tag}"
    shutil.rmtree(out, ignore_errors=True)
    out.mkdir(parents=True)
    run = run_ds if args.mode == "ds" else run_offline
    ok = run(args, RemoteAPI, out)

    lines = []
    for side in ("server", "client"):
        summary = out / side / "summary.txt"
        if summary.exists():
            lines += [f"{side}: {l}" for l in summary.read_text().splitlines()]
        elif (out / side).exists():
            lines.append(f"{side}: FAIL no summary")
    # Mod script compile errors show in the game log
    for side in ("server", "client"):
        for log in (out / side).glob("*.log"):
            for l in log.read_text(errors="replace").splitlines():
                if "OreDetectorGps" in l and ("rror" in l or "failed" in l):
                    lines.append(f"{side}: FAIL {log.name}: {l.strip()[:300]}")
    cost = out / "client/cost.tsv"
    print("\n".join(lines))
    if cost.exists():
        print(cost.read_text().strip())
    print(f"results in {out}")
    return 0 if ok and lines and not any("FAIL" in l for l in lines) else 1


if __name__ == "__main__":
    sys.exit(main())
