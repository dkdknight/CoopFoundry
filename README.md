# CoopFoundry – Multiplayer for Captain of Industry

**Build your island together: co-op for 2 to 8 players, over Steam, the internet or a local network.**

[![Latest release](https://img.shields.io/github/v/release/dkdknight/CoopFoundry?include_prereleases&label=download)](https://github.com/dkdknight/CoopFoundry/releases/latest)
[![Discord](https://img.shields.io/badge/Discord-join-5865F2?logo=discord&logoColor=white)](https://discord.gg/DfMxFUQZCR)
[![Ko-fi](https://img.shields.io/badge/support-Ko--fi-ff5e5b)](https://ko-fi.com/knighthd)
[![License: GPL-3.0](https://img.shields.io/badge/license-GPL--3.0-blue)](LICENSE)

Each player plays in their own copy of the game. CoopFoundry runs the same simulation on every computer, step by step: the host decides the order of every player's actions, the games are compared continuously, and they repair themselves if they ever drift apart.

**Join the [Discord](https://discord.gg/DfMxFUQZCR)** to find players, get help and follow the development.

> **CoopFoundry is a beta.** Long sessions work, but desyncs can still happen. **Play on a copy of your save**, and please [report problems](#reporting-a-problem) with your logs: every report helps.

---

## Contents

- [Before you start](#before-you-start)
- [Install and play](#install-and-play)
- [What you can do](#what-you-can-do)
- [Dedicated server (experimental)](#dedicated-server-experimental)
- [Mods](#mods)
- [Known limitations](#known-limitations)
- [Troubleshooting](#troubleshooting)
- [Reporting a problem](#reporting-a-problem)
- [For developers](#for-developers)
- [Credits and support](#credits-and-support)

---

## Before you start

| Requirement | Why |
|---|---|
| **Captain of Industry 0.8.8 on Windows** | 0.8.8 (Update 4.3) is the tested version. Other versions show a warning but may still connect. |
| **The same CoopFoundry version on every PC** | Players with different versions are refused when they join. The dedicated server, if you use one, needs the same version too. |
| **The same DLCs and mods on every PC** | Every game must simulate exactly the same world. |
| **Steam running** (for Steam invitations) | Invitations and the Steam relay need Steam online. Direct IP and LAN work without it. |

## Install and play

1. Download **`CoopFoundry-<version>-beta-coihub.zip`** from the [releases](https://github.com/dkdknight/CoopFoundry/releases/latest).
   The `-noexe` archive is the same without the optional installer program.
2. **Close the game**, then either:
   - copy the contents of the archive's `Manual-install` folder into the Captain of Industry folder (the one holding `Captain of Industry.exe`), or
   - run `CoopFoundryInstaller.exe` and click **Install**. Its **Uninstall** button removes exactly what it wrote.

   The archive includes BepInEx 5.4.23.5: CoopFoundry has to load before the main menu is built, which the game's own mod loader does too late. If BepInEx is already installed for another mod, copy only `BepInEx\plugins\CoopFoundry\`. The `readme.txt` in the archive gives every detail.
3. Start the game. Click the **CoopFoundry** button (bottom right, and you can drag it anywhere) or press **F10**.
4. **The host** opens the **Host** tab, picks a save and the number of players (2 to 8), then invites friends through the Steam overlay or hosts over direct IP / LAN.
5. **The others** accept the Steam invitation, or open the **Join** tab and type the host's address. The host's save is sent to them and checked automatically before play starts.

**Ports:** Steam invitations need no open port. A direct internet connection uses **TCP 28080** by default, which the host may have to forward on their router. A LAN game needs nothing.

## What you can do

### Everything is shared

- Building, demolition, upgrades, cut and paste, conveyors and pipes.
- Vehicles, terrain designations, research, storage and priority settings.
- Pause and game speed (×1, ×2, ×3) apply to every player at once.

### Join and leave freely

- A player can **join a game already under way**: they receive the world as it stands, then catch up while everybody else keeps playing.
- A player who loses their connection can **come back**.
- The Steam lobby holds exactly the number of players the host chose; a full lobby is reported as full.

### Repairs itself

- The games compare their state continuously, backed by a full check of terrain, entities, vehicles, products, population, workers, Unity and research.
- If they drift apart, everybody is put back on the host's state and carries on. You may have to repeat the action you were doing.
- The host can create a **checkpoint** at any time from the panel.

### In-game tools

- **The CoopFoundry panel** (button or **F10**), with four tabs: **Join**, **Host**, **Dedicated servers** and **About** (version, credits, where your logs are).
- The players list, latency and a **text chat**.
- **F9** points at what your camera is looking at, for every other player.
- **Smooth simulation** (host setting, on by default): one simulation step at a time at normal speed, for goods that move cleanly on belts and builds that answer at once. At ×2 and ×3, each exchange carries several steps so the chosen speed is reached.

## Dedicated server (experimental)

`CoopFoundry-<version>-beta-server.zip` runs an island on a PC where nobody plays, without starting the game window and without a graphics card. It needs Captain of Industry installed on that PC (it uses the game's own files and ships none of them).

- Settings in `server.cfg`: save, name, port, password, players, game speed.
- `CoopFoundryServer.exe --check-load` loads the island and its mods, simulates a few seconds and says whether it works.
- Players find it in the **Dedicated servers** tab (favourites, LAN search) or join its address directly.
- Console and chat commands: `status`, `speed <n>`, `pause`, `resume`, `save`, `say`, `quit`.
- Ports: TCP 28080 for players, UDP 28080 to be seen in the server list.

The full guide is `README-SERVER.txt` in the archive. The server is still experimental: for now, a player-hosted game is the most reliable way to play.

## Mods

**Every player needs the same mods, in the same version.** Mods that only add content or change data work when everybody has them. Mods that run their own simulation code may cause desyncs; CoopFoundry includes compatibility fixes for some of them, such as WindPower.

Some third-party mods have not been updated for game 0.8.8 yet and fail even in a solo game. Check that your mods work on their own before reporting a multiplayer problem.

**Mod authors:** if your mod breaks a session, open an [issue](https://github.com/dkdknight/CoopFoundry/issues) or come and talk on the [Discord](https://discord.gg/DfMxFUQZCR). We can work together on making it work in co-op.

## Known limitations

- **Windows only.**
- **Latency:** every exchange waits for all players, so a distant connection can make building feel less immediate, especially at ×2 and ×3. At those speeds goods may also jump on belts for a frame.
- **Steam invitations are slower to transfer the save** than a direct connection: minutes rather than seconds on a large island. The pace is set by Steam's relay, not by the mod.
- **Tutorials are per player:** each player keeps their own tutorial progress.
- **The dedicated server is experimental.**

What changed: [changelog](publishing/changelog.txt).

## Troubleshooting

| Problem | What to do |
|---|---|
| "Version incompatible" when joining | Every player (and the server) must have the same CoopFoundry version. Update everyone to the latest release. |
| The game does not show the CoopFoundry button | Check that `winhttp.dll`, `doorstop_config.ini` and the `BepInEx` folder are next to `Captain of Industry.exe`, and that `BepInEx\plugins\CoopFoundry\` exists. |
| A friend cannot connect over direct IP | Forward TCP port 28080 on the host's router, or use a Steam invitation instead. |
| ×2 or ×3 has no effect | Update to 0.7.17 or later. |
| The session reloads again and again | Check that every player has the same game version, DLCs and mods, then [report it](#reporting-a-problem) with the logs. |
| Other mods stop loading after installing | Don't copy the files next to the archive's readme (`manifest.json`, `0Harmony.dll`...) into the game folder: only the contents of `Manual-install`. |

## Reporting a problem

A question, or stuck? Ask on the [Discord](https://discord.gg/DfMxFUQZCR).

Found a bug? Open an [issue](https://github.com/dkdknight/CoopFoundry/issues). **Without logs, a desync can rarely be found**; with them, most bugs are fixed in the next version.

1. **Every player's session logs:** `<game folder>\CoopCaptain\logs\`, the newest file from each PC. The **About** tab shows where yours are.
2. **The game's own logs**, if the game itself showed an error: `%APPDATA%\Captain of Industry\Logs\`.
3. **Diagnostic snapshots**, if a message mentioned them: `<game folder>\CoopCaptain\sessions\diagnostics\`. They contain your island's full state, so share them only if you are comfortable with that.
4. **Who was hosting, what you were doing just before, and when** (your clock), plus the message shown in the panel.

---

## For developers

### How it works

| Part | Folder | Role |
|---|---|---|
| Mod | `src/CoopCaptain` | BepInEx plugin: session and network link (TCP and Steam relay, encrypted), lockstep scheduling, capture and replay of the game's input commands, state comparison and resync, the panel. |
| Bootstrap | `src/Bootstrap` | Small BepInEx loader. |
| Installer | `src/Installer` | Optional Windows installer and uninstaller. |
| Dedicated server | `src/Server` | Runs the game's simulation without Unity's rendering. |
| Tests | `tests` | Automated tests run by `build.ps1`. |
| Publishing | `publishing` | Readme, changelog and manifest shipped with releases. |

Every player's commands are captured from the game's input scheduler, sent to the host, ordered into frames and executed from the same serialized data on every PC. The results are compared each frame, backed by periodic deterministic fingerprints of the whole world.

### Building

You need:

- Windows, the .NET SDK and the **.NET Framework 4.8 Developer Pack**;
- Captain of Industry installed, with this repository **inside the game folder** (next to `Captain of Industry.exe`): the build references the game's own DLLs in `Captain of Industry_Data/Managed`, which are never copied into this repository;
- BepInEx 5.4.23.5 in `tools/BepInEx-5.4.23.5`: `node tools/fetch-bepinex.mjs` downloads it and checks its hash;
- Harmony 2.4.2 (`Lib.Harmony` from NuGet, `net48` build) at `tools/harmony-pardeike/0Harmony.dll`; the expected hash is in `tools/harmony-pardeike/README.txt`.

Then:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1            # build and run the tests
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Install   # same, then install into the game
powershell -NoProfile -ExecutionPolicy Bypass -File build-server.ps1     # dedicated server
powershell -NoProfile -ExecutionPolicy Bypass -File package-hub.ps1      # player archives
powershell -NoProfile -ExecutionPolicy Bypass -File package-server.ps1   # server archive
```

### Rules

CoopFoundry respects MaFi Games' modding policy. It never bypasses the game's protection measures, and this repository contains **no game code**, decompiled or otherwise. Pull requests must keep it that way.

---

## Credits and support

- **[Knight-HD](https://github.com/dkdknight)**: author and maintainer.
- **Atomic**: tester.
- **Everyone who played and sent logs:** most fixes came from those reports.

CoopFoundry is free and open source, under the [GNU General Public License v3](LICENSE): you may use, study, change and share it, and a project that includes CoopFoundry's code must be shared under the same license. Third-party components (BepInEx, Harmony) keep their own MIT licenses, see [THIRD-PARTY-NOTICES](publishing/THIRD-PARTY-NOTICES.txt).

Come and talk on the [Discord](https://discord.gg/DfMxFUQZCR). If you enjoy CoopFoundry, you can support its development on [Ko-fi](https://ko-fi.com/knighthd).

[![Support CoopFoundry on Ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/knighthd)

*CoopFoundry is not affiliated with MaFi Games. Captain of Industry is a trademark of its owners.*
