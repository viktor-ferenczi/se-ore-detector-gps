#!/usr/bin/env python3
"""
Renames the mod project, replaces its GUID and configures the local build paths.
Requires Python 3.12 or newer. Works on Windows and Linux.
"""

import os
import re
import sys
import uuid
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import Iterator

if sys.platform == "win32":
    import winreg

DRY_RUN = False

TEMPLATE_NAME = "ModTemplate"
TEMPLATE_NAME_WITH_SPACES = "Mod Template"
TEMPLATE_GUID = "F7EA06E6-FC5B-4777-AF67-D3E8BB9D24D2"

PT_MOD_NAME = r"^([A-Z][a-z_0-9]+)+$"
RX_MOD_NAME = re.compile(PT_MOD_NAME)

# Files which may contain the template name or GUID
TEXT_FILE_EXTENSIONS = ("sln", "csproj", "cs", "md", "txt", "sbc", "xml")
ROOT_TEXT_FILES = (f"{TEMPLATE_NAME}.sln", "README.md", "SteamDescription.txt", "AGENTS.md")

# Folders never touched by the rename
SKIPPED_DIRS = {".git", ".idea", ".vs", "bin", "obj"}

USER_PROPS = "Directory.Build.props.user"

USER_PROPS_TEMPLATE = """<Project>
  <PropertyGroup>
    <!-- Folder containing SpaceEngineers.exe (empty = auto-detect from Steam) -->
    <Bin64>{bin64}</Bin64>

    <!-- Local mods folder of the game, the Mod folder of the project is linked
         into it after each build (empty = auto-detect) -->
    <Mods></Mods>
  </PropertyGroup>
</Project>
"""


def _generate_guid() -> str:
    return str(uuid.uuid4()).upper()


def _replace_text_in_file(replacements: dict[str, str], path: Path) -> None:
    is_project = path.suffix in (".sln", ".csproj", ".shproj")
    encoding = "utf-8-sig" if is_project else "utf-8"

    text = path.read_text(encoding=encoding)
    original = text

    for k, v in replacements.items():
        text = text.replace(k, v)

    if DRY_RUN or text == original:
        return

    path.write_text(text, encoding=encoding)


def _input_mod_name() -> str:
    while True:
        mod_name = input("Name of the mod (in CapitalizedWords format): ").strip()
        if not mod_name:
            break

        if RX_MOD_NAME.match(mod_name):
            break

        print("Invalid mod name, it must match regexp: " + PT_MOD_NAME)

    return mod_name


def _input_question(prompt: str, default: bool | None = None) -> bool:
    while True:
        response = input(prompt).strip().lower()

        if default is not None and len(response) == 0:
            return default

        if response in ["n", "no"]:
            return False

        if response in ["y", "yes"]:
            return True

        print("Unknown response (Y/N)")


def _iter_project_paths() -> Iterator[Path]:
    """Yields the files and folders of the mod project, files before their folder."""
    for dirpath, dirnames, filenames in os.walk(TEMPLATE_NAME, topdown=False):
        dirnames[:] = [d for d in dirnames if d not in SKIPPED_DIRS]
        if SKIPPED_DIRS & set(Path(dirpath).parts):
            continue

        for filename in filenames:
            yield Path(dirpath) / filename

        for dirname in dirnames:
            yield Path(dirpath) / dirname

    yield Path(TEMPLATE_NAME)


def _rename_project(mod_name: str) -> None:
    mod_name_with_spaces = re.sub("([A-Z])", r" \1", mod_name).lstrip()

    replacements = {
        TEMPLATE_NAME: mod_name,
        TEMPLATE_NAME_WITH_SPACES: mod_name_with_spaces,
        TEMPLATE_GUID: _generate_guid(),
    }

    paths: list[Path] = [Path(name) for name in ROOT_TEXT_FILES if os.path.isfile(name)]
    paths.extend(_iter_project_paths())

    print("Replacing the template name in:")
    for path in paths:
        if path.is_file() and path.suffix.lstrip(".") in TEXT_FILE_EXTENSIONS:
            print(f"  {path}")
            _replace_text_in_file(replacements, path)

    # Files and folders are yielded bottom-up, so renaming a folder never
    # invalidates the paths of its content which were renamed already
    if not DRY_RUN:
        for path in paths:
            if TEMPLATE_NAME in path.name:
                path.rename(path.with_name(path.name.replace(TEMPLATE_NAME, mod_name)))

    print(f"Renamed the project to {mod_name}")


def _get_windows_steam_path() -> str | None:
    try:
        reg = winreg.ConnectRegistry(None, winreg.HKEY_LOCAL_MACHINE)
        key = winreg.OpenKey(reg, r"SOFTWARE\WOW6432Node\Valve\Steam")
        (path, _) = winreg.QueryValueEx(key, "InstallPath")
        return path
    except OSError:
        return None


def _get_linux_steam_path() -> str | None:
    candidates = []

    for env_name in ("STEAM_DIR", "STEAM_HOME"):
        env_path = os.environ.get(env_name)
        if env_path:
            candidates.append(Path(env_path).expanduser())

    home = Path.home()
    candidates.extend(
        [
            home / ".steam" / "steam",
            home / ".local" / "share" / "Steam",
            home / ".var" / "app" / "com.valvesoftware.Steam" / ".local" / "share" / "Steam",
        ]
    )

    for path in candidates:
        if (path / "steamapps" / "libraryfolders.vdf").is_file():
            return str(path)

    for path in candidates:
        if path.exists():
            return str(path)

    return None


def _get_steam_path() -> str | None:
    if sys.platform == "win32":
        return _get_windows_steam_path()

    return _get_linux_steam_path()


def _parse_valve_key_values(vdf: str) -> dict[str, object]:
    tokens = re.findall(r'"((?:\\.|[^"\\])*)"|([{}])', vdf)
    index = 0

    def decode_value(value: str) -> str:
        return value.replace(r"\\", "\\").replace(r"\"", '"')

    def read_token() -> str:
        nonlocal index
        if index >= len(tokens):
            raise ValueError("Unexpected end of Valve VDF data")

        quoted, brace = tokens[index]
        index += 1
        return decode_value(quoted) if quoted else brace

    def read_object() -> dict[str, object]:
        result: dict[str, object] = {}

        while index < len(tokens):
            key = read_token()
            if key == "}":
                return result

            value = read_token()
            if value == "{":
                result[key] = read_object()
            elif value == "}":
                raise ValueError("Unexpected closing brace in Valve VDF data")
            else:
                result[key] = value

        return result

    return read_object()


def _get_install_location(vdf_path: Path, app_id: str) -> str | None:
    libraryfolders = _parse_valve_key_values(vdf_path.read_text(encoding="utf-8"))["libraryfolders"]
    assert isinstance(libraryfolders, dict)

    for folder in libraryfolders.values():
        assert isinstance(folder, dict)
        apps = folder.get("apps")
        library = folder.get("path")
        if not isinstance(apps, dict) or not isinstance(library, str) or app_id not in apps:
            continue

        manifest_path = Path(library) / "steamapps" / f"appmanifest_{app_id}.acf"
        if not manifest_path.is_file():
            continue

        app_state = _parse_valve_key_values(manifest_path.read_text(encoding="utf-8"))["AppState"]
        assert isinstance(app_state, dict)
        install_dir = app_state["installdir"]
        assert isinstance(install_dir, str)

        return str(Path(library) / "steamapps" / "common" / install_dir)

    return None


def _update_props(game_dir: str) -> None:
    """Write the detected Bin64 path into the git-ignored local overrides file."""
    bin64_dir = str(Path(game_dir) / "Bin64")

    if not os.path.isfile(USER_PROPS):
        with open(USER_PROPS, "wt", encoding="utf-8") as f:
            f.write(USER_PROPS_TEMPLATE.format(bin64=bin64_dir))
        print(f"Created {USER_PROPS}")
        return

    # Keep any other overrides the developer may have added
    parser = ET.XMLParser(target=ET.TreeBuilder(insert_comments=True))
    tree = ET.parse(USER_PROPS, parser)
    root = tree.getroot()

    group = root.find("PropertyGroup")
    if group is None:
        group = ET.SubElement(root, "PropertyGroup")

    bin64 = group.find("Bin64")
    if bin64 is None:
        bin64 = ET.SubElement(group, "Bin64")

    bin64.text = bin64_dir

    tree.write(USER_PROPS)
    print(f"Updated {USER_PROPS}")


def _configure_paths() -> None:
    if not _input_question("Auto-detect the install location of Space Engineers? (Y/N) [Y]: ", True):
        print(f"Please add the paths manually to '{USER_PROPS}'")
        return

    steam_path = _get_steam_path()
    if steam_path is None:
        print("Could not find the Steam install location.")
        print(f"Please add the paths manually to '{USER_PROPS}'")
        return

    game_dir = _get_install_location(Path(steam_path) / "steamapps" / "libraryfolders.vdf", "244850")
    if game_dir is None:
        print("Could not find the Space Engineers install location.")
        print(f"Please add the paths manually to '{USER_PROPS}'")
        return

    print(f"Found Space Engineers under {game_dir}")
    _update_props(game_dir)


def main() -> None:
    os.chdir(Path(__file__).resolve().parent)

    if os.path.isfile(f"{TEMPLATE_NAME}.sln"):
        mod_name = _input_mod_name()
        if mod_name:
            _rename_project(mod_name)
        else:
            print("Skipping the project rename")

    _configure_paths()

    input("Done. (Press Enter to exit)")


if __name__ == "__main__":
    main()
