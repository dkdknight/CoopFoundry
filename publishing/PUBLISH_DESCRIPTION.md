# CoopFoundry Multiplayer

## English short description

Two-player co-op: Steam invitations and relay, direct IP/LAN, automatic save transfer, host-authoritative simulation with self-healing synchronization.

## English description

One island, two captains.

CoopFoundry brings two-player cooperative multiplayer to Captain of Industry. The host picks a save and invites a friend through the Steam overlay. The invited player accepts, connects through Steam relay, and receives the island automatically before play begins. No port to open, no session code to type, no server to rent. Direct IP and LAN connections are there for players who prefer them.

Both computers run the same simulation in lockstep. You each keep your own camera and your own tools: one of you can lay out a smelting line while the other runs mining contracts across the map. Everything either of you builds appears for both, in the same order, on the same tick.

Features:

- Private two-player Steam lobby, overlay invitation, and Steam relay transport, with nothing to configure.
- Direct IP connection without a session code, and automatic LAN lobby discovery.
- Encrypted and authenticated session traffic.
- Automatic host save transfer with integrity verification before play starts.
- Everything shared: building, demolition, conveyors and pipes, vehicles, terrain designations, research, storage and priority settings.
- Host-controlled pause and game speed, so nobody is left behind.
- Self-healing synchronization: the two simulations are compared on every frame, backed by a full deterministic check of terrain, entities, vehicles, products, population, workers, unity and research. On the rare occasion the two drift apart, both players are put back on the host's state immediately and carry on.
- Reconnection, manual recovery checkpoints, latency display, and in-game text chat.

Good to know:

- Two players per island. There is no dedicated server; the host's game is the reference.
- Captain of Industry 0.8.7c is the tested version. Other versions show a warning but are allowed to connect. Both players need the same CoopFoundry version and the same DLC files.
- Other gameplay or simulation mods are not supported yet.
- Direct TCP uses port 28080 by default and may require port forwarding. Steam relay needs no open port.
- Every frame waits for both players, so a long-distance connection caps how fast the simulation runs when time is accelerated. On a good link, full speed.
- As with any mod that touches saves, start on a copy of an island you would miss.

Installation: close the game and copy the contents of the archive's `CoopFoundry` folder into the Captain of Industry installation folder, on both machines. The archive includes BepInEx 5.4.23.5 because CoopFoundry must load before the main menu is built; the in-game mod selector runs too late to offer a connection screen.

## Description courte française

Coop à deux joueurs : invitations et relais Steam, IP/LAN, transfert automatique de la sauvegarde, simulation autoritaire de l'hôte et resynchronisation automatique.

## Description française

Une île, deux capitaines.

CoopFoundry ajoute un mode coopératif à deux joueurs dans Captain of Industry. L'hôte choisit une sauvegarde et invite un ami depuis l'overlay Steam. L'invité accepte, se connecte par le relais Steam et reçoit l'île automatiquement avant le lancement. Aucun port à ouvrir, aucun code de session à saisir, aucun serveur à louer. La connexion directe par IP ou par réseau local reste disponible pour ceux qui la préfèrent.

Les deux ordinateurs exécutent la même simulation en pas à pas synchronisé. Chacun garde sa caméra et ses outils : l'un peut tracer une ligne de fonderie pendant que l'autre gère les contrats miniers à l'autre bout de la carte. Tout ce que l'un des deux construit apparaît chez l'autre, dans le même ordre, au même instant de simulation.

Fonctionnalités :

- Salon Steam privé à deux joueurs, invitation par l'overlay et transport par relais Steam, sans rien à configurer.
- Connexion directe par IP sans code de session et découverte automatique des parties sur le réseau local.
- Trafic de session chiffré et authentifié.
- Transfert automatique de la sauvegarde de l'hôte, vérifiée avant le début de la partie.
- Tout est partagé : construction, démolition, convoyeurs et conduites, véhicules, désignations de terrain, recherche, réglages de stockage et de priorité.
- Pause et vitesse du jeu contrôlées par l'hôte, pour que personne ne soit distancé.
- Resynchronisation automatique : les deux simulations sont comparées à chaque trame, avec en complément un contrôle déterministe complet du terrain, des entités, des véhicules, des produits, de la population, des travailleurs, de l'unité et de la recherche. Dans les rares cas où elles s'écartent, les deux joueurs repartent immédiatement de l'état de l'hôte et la partie continue.
- Reconnexion, points de reprise manuels, affichage de la latence et discussion textuelle en jeu.

Bon à savoir :

- Deux joueurs par île. Il n'y a pas de serveur dédié : la partie de l'hôte fait référence.
- Captain of Industry 0.8.7c est la version testée. Les autres versions affichent un avertissement mais peuvent se connecter. Les deux joueurs doivent employer la même version de CoopFoundry et les mêmes DLC.
- Les autres mods modifiant le gameplay ou la simulation ne sont pas encore pris en charge.
- La connexion directe utilise le port TCP 28080 par défaut et peut nécessiter une redirection. Le relais Steam ne demande aucun port ouvert.
- Chaque trame attend les deux joueurs : une connexion lointaine plafonne donc la vitesse de simulation en temps accéléré. Sur une bonne liaison, pleine vitesse.
- Comme pour tout mod qui touche aux sauvegardes, commencez sur une copie d'une île à laquelle vous tenez.

Installation : fermez le jeu et copiez le contenu du dossier `CoopFoundry` de l'archive dans le dossier d'installation de Captain of Industry, sur les deux machines. L'archive inclut BepInEx 5.4.23.5 car CoopFoundry doit se charger avant la construction du menu principal ; le sélecteur de mods du jeu intervient trop tard pour proposer un écran de connexion.

## Suggested Hub settings

- Status: Beta
- Categories: Gameplay, Quality of Life, UI
- Tested game version: 0.8.7c; other versions allowed with a warning
- Installation type: manual / BepInEx 5.4.23.5 included
- License: select COI-Open or COI-Keep during upload according to the author's preference
