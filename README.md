# AstralDivide

**English** | [简体中文](README.zh-CN.md)

Source code of AstralDivide, a mod for [SPT](https://sp-mod.com/) 5.0: two independent traders, a story that runs alongside the main one, and eighteen anime outfits from Girls' Frontline 2 with matching weapons and voices.

![AstralDivide](res/ShowCase.png)

> **1.0.0 is a beta.** Numbers and details may still change. On SPT 4.1.x, use [0.3.0](https://github.com/TricolourSky/AstralDivide/releases/tag/V0.3.0).

## What's in this repository

| Path | What it is | Builds into |
|---|---|---|
| `src/` | SPT server mod (.NET 10): registers the traders, their stock, the outfits and heads, the character weapons, and the custom bosses | `AstralDivide.dll` |
| `client/` | BepInEx 6 client plugin (.NET 10): makes the outfits wearable, hair and cloth physics, character rendering, facial expressions, thumbnails, the Services page and the custom bosses | `AstralDivide.Client.dll` |
| `LICENSE`, `NOTICE.txt` | License texts | |

Both DLLs in the release are built from this code.

**Not in the repository**: model bundles, voices, thumbnails, expressions and animations, physics settings, trader and weapon data and the story pack. They aren't code and ship with the release. Building this repository gives you the two DLLs and nothing else.

## Install

Players don't need to build anything:

1. Install SPT 5.0.0 and [VisitAPI 1.4.1](https://github.com/TricolourSky/VisitAPI/releases).
2. Close the game and the SPT server.
3. Download the archive from the link in the [release notes](https://github.com/TricolourSky/AstralDivide/releases) and extract it into your SPT root folder, the one that contains `BepInEx` and `SPT_Runtime`.

## Build from source

You need:

- The .NET 10 SDK.
- An installed copy of SPT 5.0.0 that has reached the main menu at least once. The client project references the game's and BepInEx's assemblies, and `BepInEx\interop` is generated the first time the game starts. This repository contains no game files.

The server project builds against the official `SPTushonka.*` 5.0.0 NuGet packages and doesn't need the game.

`<SPT>` below is your SPT root folder:

```
dotnet build src\AstralDivide.csproj -c Release
dotnet build client\AstralDivide.Client.csproj -c Release -p:GameDir=<SPT>
```

The DLLs end up under each project's `bin\Release\`, and your SPT folder is left alone. Add `-p:Deploy=true` to copy them straight into SPT (the server project also needs `-p:SptDir=<SPT>\SPT_Runtime`). Close the game and the server first.

## License

- **Code**: GNU General Public License v3.0, see [LICENSE](LICENSE).
- **Images and story made by the author**: © TricolourSky, CC BY-NC-ND 4.0.
- **Character and weapon models, textures, voices, expressions, some of the animations and the clothing thumbnails**: from Girls' Frontline 2: Exilium. They belong to Sunborn and are not covered by the licenses above.

See [NOTICE.txt](NOTICE.txt) for the details.

AstralDivide is a non-commercial fan work. It is not affiliated with or endorsed by Sunborn, Battlestate Games or the SPT team.
