# CoopFoundry Multiplayer

## English short description

Co-op for 2 to 8 players: Steam invitations and relay, direct IP/LAN, join a game in progress, automatic save transfer, host-authoritative simulation with self-healing synchronization.

## English description

One island, several captains.

CoopFoundry brings cooperative multiplayer to Captain of Industry, for two to eight players. The host picks a save, chooses how many players the island will hold, and invites friends through the Steam overlay. Invited players accept, connect through Steam relay, and receive the island automatically before play begins. No port to open, no session code to type. Direct IP and LAN connections are there for players who prefer them.

Every computer runs the same simulation in lockstep. Each player keeps their own camera and their own tools: one of you can lay out a smelting line while another runs mining contracts across the map. Everything anyone builds appears for everybody, in the same order, on the same tick.

Features:

- Private Steam lobby sized to the number of players chosen, overlay invitations and Steam relay transport, with nothing to configure.
- Direct IP connection without a session code, and automatic LAN discovery.
- Encrypted and authenticated session traffic.
- Automatic host save transfer, checked before play starts.
- Join a game already under way: the newcomer receives the world as it stands and replays what they missed while everybody else keeps playing. A disconnected player can come back.
- Everything shared: building, demolition, cut and paste, conveyors and pipes, vehicles, terrain designations, research, storage and priority settings.
- Pause and game speed apply to every player at once. Smooth simulation by default (one step at a time at normal speed), with x2 and x3 available.
- Self-healing synchronization: the simulations are compared continuously, backed by a full deterministic check of terrain, entities, vehicles, products, population, workers, unity and research. If they ever drift apart, everybody is put back on the host's state and carries on.
- A tabbed panel (Join, Host, Dedicated servers, About), opened from a button you can drag anywhere on screen, with latency display and in-game text chat.

Good to know:

- Captain of Industry 0.8.8 is the tested version. Other versions show a warning but may still connect. Every player needs the same CoopFoundry version and the same mod and DLC files.
- Other gameplay mods are not supported yet. An unattended dedicated server exists but is still experimental.
- Steam invitations carry the save more slowly than a direct connection (minutes rather than seconds on a large island); that pace comes from Steam's relay. Direct Internet connections use TCP port 28080 by default and may need port forwarding.
- Every exchange waits for all players, so a long-distance connection can make building feel less immediate, especially at x2 and x3.
- As with any mod that touches saves, start on a copy of an island you would miss.

Installation: close the game and follow the readme in the archive. The archive includes BepInEx 5.4.23.5 because CoopFoundry must load before the main menu is built; the in-game mod selector runs too late to offer a connection screen.

Source code: https://github.com/dkdknight/CoopFoundry (GPL-3.0).

## Description courte française

Coop de 2 à 8 joueurs : invitations et relais Steam, IP/LAN, arrivée en cours de partie, transfert automatique de la sauvegarde, simulation autoritaire de l'hôte et resynchronisation automatique.

## Description française

Une île, plusieurs capitaines.

CoopFoundry ajoute un mode coopératif à Captain of Industry, de deux à huit joueurs. L'hôte choisit une sauvegarde, règle le nombre de joueurs que l'île accueillera et invite ses amis depuis l'overlay Steam. Les invités acceptent, se connectent par le relais Steam et reçoivent l'île automatiquement avant le lancement. Aucun port à ouvrir, aucun code de session à saisir. La connexion directe par IP ou par réseau local reste disponible pour ceux qui la préfèrent.

Tous les ordinateurs exécutent la même simulation, pas à pas. Chacun garde sa caméra et ses outils : l'un peut tracer une ligne de fonderie pendant qu'un autre gère les contrats miniers à l'autre bout de la carte. Tout ce qu'un joueur construit apparaît chez tous les autres, dans le même ordre, au même instant de simulation.

Fonctionnalités :

- Salon Steam privé à la taille choisie, invitations par l'overlay et transport par relais Steam, sans rien à configurer.
- Connexion directe par IP sans code de session et découverte automatique des parties sur le réseau local.
- Trafic de session chiffré et authentifié.
- Transfert automatique de la sauvegarde de l'hôte, vérifiée avant le début de la partie.
- Arrivée en cours de partie : le nouveau joueur reçoit le monde tel qu'il est, puis rattrape son retard pendant que les autres continuent de jouer. Un joueur déconnecté peut revenir.
- Tout est partagé : construction, démolition, couper-coller, convoyeurs et conduites, véhicules, désignations de terrain, recherche, réglages de stockage et de priorité.
- La pause et la vitesse du jeu s'appliquent à tous les joueurs en même temps. Simulation fluide par défaut (un pas à la fois en vitesse normale), avec ×2 et ×3 disponibles.
- Resynchronisation automatique : les simulations sont comparées en permanence, avec en complément un contrôle complet du terrain, des entités, des véhicules, des produits, de la population, des travailleurs, de l'unité et de la recherche. Si elles s'écartent, tout le monde repart de l'état de l'hôte et la partie continue.
- Un panneau à onglets (Rejoindre, Héberger, Serveurs dédiés, Infos), ouvert par un bouton que l'on peut déplacer n'importe où à l'écran, avec affichage de la latence et discussion textuelle en jeu.

Bon à savoir :

- Captain of Industry 0.8.8 est la version testée. Les autres versions affichent un avertissement mais peuvent se connecter. Tous les joueurs doivent avoir la même version de CoopFoundry et les mêmes mods et DLC.
- Les autres mods de gameplay ne sont pas encore pris en charge. Un serveur dédié sans joueur existe, mais il est encore expérimental.
- Les invitations Steam transmettent la sauvegarde plus lentement qu'une connexion directe (des minutes au lieu de quelques secondes sur une grande île) : c'est le relais de Steam qui impose ce rythme. La connexion directe par Internet utilise le port TCP 28080 par défaut et peut demander une redirection.
- Chaque échange attend tous les joueurs : une connexion lointaine peut rendre la construction moins immédiate, surtout en ×2 et ×3.
- Comme pour tout mod qui touche aux sauvegardes, commencez sur une copie d'une île à laquelle vous tenez.

Installation : fermez le jeu et suivez le readme de l'archive. L'archive inclut BepInEx 5.4.23.5, car CoopFoundry doit se charger avant la construction du menu principal ; le sélecteur de mods du jeu intervient trop tard pour proposer un écran de connexion.

Code source : https://github.com/dkdknight/CoopFoundry (GPL-3.0).

## Suggested Hub settings

- Status: Beta
- Categories: Gameplay, Quality of Life, UI
- Tested game version: 0.8.8; other versions allowed with a warning
- Installation type: manual / BepInEx 5.4.23.5 included
- License: GPL-3.0 (source on GitHub)
