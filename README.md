# Ore Detector Gps

This is a template repository to build new Space Engineers mods. It works on both Windows and Linux.

## Prerequisites

- [Space Engineers](https://store.steampowered.com/app/244850/Space_Engineers/)
- [Python 3.12](https://python.org) (requires 3.12 or newer, needed only for the project setup)
- [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
- [.NET Framework 4.8.1 Developer Pack](https://dotnet.microsoft.com/en-us/download/dotnet-framework/net481) (Windows only, recommended for Visual Studio)

The Mod SDK is **not** needed anymore, the project references the game assemblies from the
game's own `Bin64` folder.

## Create your project

1. Click on **Use this template** (top right corner on GitHub) and follow the wizard to create your repository
2. Clone your repository to have a local working copy
3. Run `setup.py`, enter the name of your mod project in `CapitalizedWords` format
4. Let `setup.py` auto-detect your install location or fill it in manually
5. Open the solution in Visual Studio or Rider, or build it from the command line with `dotnet build`
6. Build the solution, it links the `Mod` folder of the project into the local mods folder of the game (see the build log for the path)
7. Add the local mod to a world you will use to test it during development
8. Replace the contents of this file with the description of your mod intended for developers, link your workshop mod once it is published
9. Write the code of your mod in the `Mod/Data/Scripts` folder of the project, follow the TODO comments, see tutorials and the source code of other mods as examples
10. Fill the `SteamDescription.txt` file with the description intended for players (use this when you publish the mod)
11. Create a good thumbnail image in `Mod/thumb.jpg` (use this when you publish the mod)
12. After you first publish your mod, make sure to commit the `modinfo.sbmi` file created by SE in the `Mod` folder of the project to your repository

_Good luck!_

## Remarks

### The project is for the IDE only

The game compiles the scripts under `Mod/Data/Scripts` itself when a world with the mod is loaded.
The DLL built by this project is never used by the game, the project exists to have IDE support
(code completion, navigation, refactoring) and compile checks. It references only the assemblies
the game's mod compiler references, so the IDE does not offer APIs which are not available to mods.

The game compiles mods as C# 6, therefore the project is restricted to that language version.
Only whitelisted APIs can be used from mods, the IDE cannot check that, the game will tell.

### Folder path overrides

`Directory.Build.props` **is** committed and declares the overridable folder paths with empty
defaults:

- `Bin64` — the folder containing `SpaceEngineers.exe`
- `Mods` — the local mods folder of the game the `Mod` folder is linked into after each build

It optionally imports `Directory.Build.props.user` from the repository root, which is **not
committed** (matched by `*.user` in `.gitignore`), so each contributor keeps their own local
paths there.

To override a path manually, copy the first `PropertyGroup` of `Directory.Build.props` into
`Directory.Build.props.user`, wrapped into a top-level `<Project>` element, and fill in your
paths. `setup.py` writes that file for you with the auto-detected install location, creating
it if needed and keeping any other overrides already in it.

Leaving a path empty (or having no `Directory.Build.props.user` at all) falls back to the
auto-detection in `Directory.Build.props`, which reads the Steam registry keys on Windows and
the usual Steam locations on Linux, then resolves the game through Steam's `libraryfolders.vdf`,
so installs on a secondary Steam library are found as well.

The local mods folder defaults to `%AppData%\SpaceEngineers\Mods` on Windows. On Linux it is
`~/.config/SpaceEngineers/Mods` if the game runs natively via [Pulsar](https://github.com/SpaceGT/Pulsar),
otherwise the `Mods` folder inside the Proton prefix of the game (under `steamapps/compatdata/244850`
of the Steam library holding the game). The native folder takes precedence if both exist.

The build fails with a clear message if `Bin64` cannot be resolved, and warns instead of failing
if the local mods folder cannot be resolved.

### Deployment

Each successful build makes sure the `Mod` folder of the project is linked into the local mods
folder of the game as `<Mods>/<ModName>`. It is a directory junction on Windows and a symlink on
Linux, so the game always loads your mod straight from your working copy. There is nothing to copy,
just rebuild or reload the world after changing the code.

A stale link (for example after moving the working copy) is recreated by the next build. A real
folder with the same name is left untouched, the build reports its path instead.

### Debugging your mod

1. Enable the **Mod Debugging** plugin (`austinvaness/ModDebugBuild`) in Pulsar, it loads local mods in a debuggable mode
2. Make sure the build linked the `Mod` folder into the local mods folder of the game (see the build log)
3. Start the game via Pulsar, then attach the debugger of your IDE to the game process
4. Load your test world, which has the in-development mod loaded from its local folder
5. You should be able to set breakpoints in your mod's code now

Remarks
- Hot reloading (changing the code on the fly) may work, but is generally unreliable.
- Debugging is compatible with the mod compilation cache of the Performance Improvements plugin.
- On Linux the game runs on .NET 10 via Pulsar, debugging of mods there is not verified yet.

### AI assisted mod development

Please consider using [se-dev-skills](https://github.com/viktor-ferenczi/se-dev-skills/) for better outcomes.

## Troubleshooting

### The game does not pick up my source code changes

Once the `Mod` folder is linked into the local mods folder of the game, the game loads the
scripts from your working copy. You need to load a world which has your local mod included.
The mod will not work in multiplayer until you publish it on Steam.

If the link is missing or stale, then rebuild the project and look for the deployment message in
the build log. If a real folder with the mod's name exists in the local mods folder (for example a
copy of the mod), then delete it first, the build never touches it.

### Accidentally deleted the `modinfo.sbmi` file

Recreate the file from this template, fill the missing IDs accordingly:

```xml
<?xml version="1.0"?>
<MyObjectBuilder_ModInfo xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <SteamIDOwner>YOUR-STEAM-ID</SteamIDOwner>
  <WorkshopId>0</WorkshopId>
  <WorkshopIds>
    <WorkshopId>
      <Id>WORKSHOP-ID-OF-YOUR-MOD</Id>
      <ServiceName>Steam</ServiceName>
    </WorkshopId>
  </WorkshopIds>
</MyObjectBuilder_ModInfo>
```

You can get the IDs from the Steam URLs. Your Steam profile link has your Steam ID in it. The link to your mod has an `id` URL parameter.

### The debugger does not stop at my breakpoints

The path of the source file in your IDE must be the same as the path of the same files in your local mods folder.

If they do not match (you copied the source files instead of linking the folder), then the IDE won't be able to pair up the source files, therefore cannot establish the breakpoints in the assembly at runtime.

### Clean build

Run `clean.sh` (Linux) or `Clean.bat` (Windows) to delete the `bin` and `obj` folders, then rebuild.
