CoopFoundry Multiplayer 0.7.17 beta
Captain of Industry 0.8.8 - Windows x64

ENGLISH

INSTALLATION - BY HAND
1. Close Captain of Industry.
2. Open the "Manual-install" folder and copy its contents into the Captain of Industry installation folder, the one holding "Captain of Industry.exe". That is BepInEx\, winhttp.dll, doorstop_config.ini and .doorstop_version.
3. Start the game and open "Multiplayer - CoopFoundry" from the main menu.

Copy nothing else next to the game executable. The files beside this readme - manifest.json, 0Harmony.dll, changelog.txt, thumbnail.png - stay where they are: two of those names belong to the game, and replacing them stops every other mod you have from loading. To uninstall, delete the four items you copied, or only BepInEx\plugins\CoopFoundry\ if another mod uses BepInEx too.

INSTALLATION - WITH THE PROGRAM, IF YOU PREFER
CoopFoundryInstaller.exe is not in every download: the mod site does not accept .exe files, so that
copy is published separately. If you have it, run it and click Install. It finds the game by itself, writes the same four items, and keeps a record of them, so Uninstall removes exactly what it wrote and puts back anything it replaced. Useful for switching between a co-op island and a modded solo island.

The program is not code-signed, so Windows may say the publisher is unknown: "More info" then "Run anyway". If that bothers you, or your antivirus objects, use the manual folder - it installs the same files.

If BepInEx is already installed for another mod, copy only Manual-install\BepInEx\plugins\CoopFoundry\ and leave BepInEx\core\ alone.

Version 0.8.8 is the tested game version. Other game versions show a warning but may still connect. Every player needs the same CoopFoundry protocol and mod/DLC files.

The host selects an existing save, sets how many players the island will hold, then uses a private Steam invitation or direct IP/LAN hosting. Joining players receive the host save automatically before play. Direct IP requires only the host address and port; no session code is needed. The host remains authoritative after a confirmed desynchronization.

Two to eight players per island. Somebody who disconnects can come back, and a player can join a game already under way: they are handed the world as it stands and replay what they missed while everybody else keeps playing.

Steam invitations require Steam online and carry the save far more slowly than a direct connection - minutes rather than seconds on a large island. That pace is Steam's relay, not the mod. Direct Internet connections may require TCP port 28080 forwarding. Other gameplay mods are not supported yet, and an unattended dedicated host is being worked on but is not ready. As with any mod that touches saves, start on a copy of an island you would miss.

FRANCAIS

INSTALLATION - À LA MAIN
1. Fermez Captain of Industry.
2. Ouvrez le dossier « Manual-install » et copiez son contenu dans le dossier d'installation de Captain of Industry, celui qui contient « Captain of Industry.exe ». C'est-à-dire BepInEx\, winhttp.dll, doorstop_config.ini et .doorstop_version.
3. Lancez le jeu puis ouvrez « Multijoueur - CoopFoundry » depuis le menu principal.

Ne copiez rien d'autre à côté de l'exécutable. Les fichiers placés à côté de ce readme - manifest.json, 0Harmony.dll, changelog.txt, thumbnail.png - restent où ils sont : deux de ces noms sont ceux de fichiers du jeu, et les remplacer empêche tous vos autres mods de se charger. Pour désinstaller, supprimez les quatre éléments copiés, ou seulement BepInEx\plugins\CoopFoundry\ si un autre mod utilise aussi BepInEx.

INSTALLATION - AVEC LE PROGRAMME, SI VOUS PRÉFÉREZ
CoopFoundryInstaller.exe n'est pas dans tous les téléchargements : le site du mod refuse les fichiers
.exe, cette copie est donc publiée à part. Si vous l'avez, lancez-le et cliquez sur Installer. Il trouve le jeu tout seul, écrit les mêmes quatre éléments, et en garde la trace : Désinstaller retire exactement ce qu'il a écrit et remet en place ce qu'il avait remplacé. Pratique pour alterner entre une île en coopération et une île solo moddée.

Le programme n'est pas signé, donc Windows peut annoncer un éditeur inconnu : « Informations complémentaires » puis « Exécuter quand même ». Si cela vous gêne, ou si votre antivirus proteste, utilisez le dossier manuel : il installe exactement les mêmes fichiers.

Si BepInEx est déjà installé pour un autre mod, copiez uniquement Manual-install\BepInEx\plugins\CoopFoundry\ et ne touchez pas à BepInEx\core\.

La version 0.8.8 est la version du jeu testée. Les autres versions affichent un avertissement mais peuvent tout de même se connecter. Tous les joueurs doivent employer le même protocole CoopFoundry et les mêmes fichiers de mod/DLC.

L'hôte choisit une sauvegarde existante, règle le nombre de joueurs que l'île accueillera, puis utilise une invitation Steam privée ou l'hébergement IP/LAN. Les joueurs qui rejoignent reçoivent automatiquement la sauvegarde avant la partie. La connexion IP demande seulement l'adresse et le port de l'hôte ; aucun code de session n'est nécessaire. L'hôte reste la référence après une désynchronisation confirmée.

De deux à huit joueurs par île. Un joueur déconnecté peut revenir, et il est possible de rejoindre une partie déjà commencée : le monde est envoyé tel qu'il est, puis le retard est rejoué pendant que les autres continuent de jouer.

Les invitations exigent Steam en ligne et transmettent la sauvegarde bien plus lentement qu'une connexion directe — des minutes au lieu de quelques secondes sur une grande île. C'est le relais de Steam qui impose ce rythme, pas le mod. Une connexion directe par Internet peut demander l'ouverture du port TCP 28080. Les autres mods de gameplay ne sont pas encore pris en charge, et l'hébergement dédié sans joueur est en cours de travail mais pas prêt. Comme pour tout mod qui touche aux sauvegardes, commencez sur une copie d'une île à laquelle vous tenez.
