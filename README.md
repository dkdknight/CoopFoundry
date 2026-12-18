# CoopFoundry — multiplayer for Captain of Industry

*[Version française plus bas](#français)*

CoopFoundry is a co-op multiplayer mod for **Captain of Industry** (Windows x64, game 0.8.8). Two to eight players share one island. Every computer runs the same simulation in lockstep: the host decides the order of commands, and everybody builds, researches and manages the island together.

- Steam invitations and Steam relay: no port to open, no code to type.
- Direct IP and LAN connections (TCP port 28080 by default).
- The host's save is sent automatically and checked before play starts.
- Players can join a game already under way, and reconnect after a disconnection.
- The simulations are compared constantly; if they ever drift apart, everybody is put back on the host's state.
- An experimental dedicated server (`src/Server`).

**Status: beta.** Start on a copy of an island you would miss.

Author: **Knight-HD** · Tester: **Atomic**

## Install

Download the latest archive from the mod's release page, close the game and follow the `readme.txt` inside. The archive ships BepInEx 5.4.23.5, because CoopFoundry has to load before the game's main menu is built.

## Build from source

Requirements:

- Windows, the .NET SDK and the **.NET Framework 4.8 Developer Pack**.
- Captain of Industry installed. This folder must sit **inside the game folder** (next to `Captain of Industry.exe`), because the build references the game's own DLLs from `Captain of Industry_Data/Managed`. Those DLLs are never copied into this repository.
- BepInEx 5.4.23.5 in `tools/BepInEx-5.4.23.5` — `node tools/fetch-bepinex.mjs` downloads it and checks its hash.
- Harmony 2.4.2 (`Lib.Harmony` from NuGet, `net48` build) at `tools/harmony-pardeike/0Harmony.dll` — see `tools/harmony-pardeike/README.txt` for the expected hash.

Then:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1            # build + tests
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Install   # build, test and install into the game
powershell -NoProfile -ExecutionPolicy Bypass -File build-server.ps1     # dedicated server
powershell -NoProfile -ExecutionPolicy Bypass -File package-hub.ps1      # release archives
```

## Repository layout

| Path | Contents |
| --- | --- |
| `src/CoopCaptain` | The mod: session, network link, lockstep, game bridge, UI |
| `src/Bootstrap` | Small BepInEx loader |
| `src/Installer` | Optional Windows installer |
| `src/Server` | Experimental dedicated server |
| `tests` | Automated tests run by `build.ps1` |
| `publishing` | Readme, changelog and manifest shipped with releases |

## Rules

CoopFoundry respects MaFi Games' modding policy. It never bypasses the game's protection measures, and this repository contains **no game code**, decompiled or otherwise.

## License

CoopFoundry is free software under the [GNU General Public License v3.0](LICENSE). If you redistribute a modified version, you must publish its source under the same license. Third-party components (BepInEx, Harmony) keep their own MIT licenses — see `publishing/THIRD-PARTY-NOTICES.txt`.

Captain of Industry is a game by MaFi Games. This project is not affiliated with or endorsed by MaFi Games.

---

## Français

CoopFoundry est un mod multijoueur coopératif pour **Captain of Industry** (Windows x64, jeu 0.8.8). De deux à huit joueurs partagent une même île. Chaque ordinateur fait tourner la même simulation, pas à pas : l'hôte fixe l'ordre des actions et tout le monde construit, recherche et gère l'île ensemble.

- Invitations et relais Steam : aucun port à ouvrir, aucun code à taper.
- Connexion directe par adresse IP ou en réseau local (port TCP 28080 par défaut).
- La sauvegarde de l'hôte est envoyée automatiquement et vérifiée avant le début de la partie.
- On peut rejoindre une partie en cours et se reconnecter après une coupure.
- Les simulations sont comparées en permanence ; si elles s'écartent, tout le monde repart de l'état de l'hôte.
- Un serveur dédié expérimental (`src/Server`).

**État : bêta.** Commencez sur une copie d'une île à laquelle vous tenez.

Auteur : **Knight-HD** · Testeur : **Atomic**

### Compiler

Ce dossier doit se trouver **dans le dossier du jeu**, car la compilation utilise les DLL du jeu installé (elles ne sont jamais copiées dans ce dépôt). Il faut aussi le .NET SDK, le pack développeur .NET Framework 4.8, BepInEx 5.4.23.5 (`node tools/fetch-bepinex.mjs`) et Harmony 2.4.2 dans `tools/harmony-pardeike/`. Ensuite, lancez `build.ps1` (les commandes sont dans la partie anglaise).

### Règles et licence

CoopFoundry respecte la politique de modding de MaFi Games : il ne contourne jamais les protections du jeu et ce dépôt ne contient **aucun code du jeu**. Le code est publié sous licence [GPL-3.0](LICENSE) : toute version modifiée redistribuée doit publier son code sous la même licence. Ce projet n'est ni affilié à MaFi Games, ni approuvé par MaFi Games.
