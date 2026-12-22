![CUCharacterLib — Casualties Unknown](docs/assets/banner.png)

# CUCharacterLib

A custom character library for **Casualties: Unknown**. Register a character once and the library handles selection, persistent identity, multiplayer synchronization and recovery after loading a save.

**0.4.4 · API v1 · Experimental** · [中文](README.md) · [API guide in Chinese](docs/cucharacterlib-api.md) · [MPL-2.0](LICENSE)

## Installation

1. Install BepInEx 5 and CUCoreLib. The reference setup uses game version 1.1.0 and CUCoreLib 1.2.1.
2. Place `CUCharacterLib.dll` and a character mod in `BepInEx/plugins/`. The library ships without playable characters.
3. Open the gallery on the right of the character selection screen and confirm your choice.

Use matching builds of the library and character mods on the host, dedicated server and every client. A placeholder cannot supply missing assets or gameplay code. Together, QoL and DDEN are optional. Edit `BepInEx/config/net.cucharacterlib.cfg` to configure the library.

## Recover your identity after reconnecting

Run `cuchar_rebuild` in your own Together console after joining the world. It takes no arguments and can only restore your own previously saved selection. Without a valid record, it displays a message and leaves your character unchanged. The cooldown is five seconds per body. This command requires no cheats and leaves achievement settings unchanged.

## Create a character

Reference `CUCharacterLib.dll` in your BepInEx plugin and register a definition in `Awake`. The [working example](README.md#注册第一个角色) adds a traveler with reduced stamina drain. Choose a unique, stable character ID for saves and multiplayer. The game keeps its native template (`experiment`, `milky` or `dune`).

The library provides reusable abilities, stat modifiers, body callbacks, medical portraits, bound items and persistent state. Character mods supply assets, balance rules and server-side validation of custom targets. Register real crafting tools and recipes through CUCoreLib.

## Build

Use a .NET SDK with C# 10 support and a local installation of the game and its required plugins. Adjust the path to your installation.

```powershell
dotnet build CUCharacterLib.csproj -c Release -p:GameDir="D:\SteamLibrary\steamapps\common\Casualties Unknown"
```

Output goes to `bin/Release/CUCharacterLib.dll`. Set `-p:CoreLibDll="full path to CUCoreLib.dll"` if the dependency is outside the plugins directory and its Together subdirectory.

## License

The source is available under [MPL-2.0](LICENSE). Independent character mods using only the public API may choose their own license. When distributing a library build, tell recipients how to obtain the corresponding MPL source, including changes to covered files. See [NOTICE](NOTICE) for artwork and third-party dependencies.
