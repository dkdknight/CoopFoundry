CoopFoundry - serveur dedie (EXPERIMENTAL)
==========================================

Heberge une ile Captain of Industry sans que personne ne joue sur la machine et sans lancer le
jeu : pas de fenetre, pas de carte graphique necessaire. Les joueurs se connectent comme a une
partie hebergee par un joueur, avec le mod CoopFoundry habituel.

INSTALLATION
1. La machine serveur doit avoir Captain of Industry installe (Steam). Le serveur utilise les
   fichiers du jeu installe ; il ne contient aucun fichier du jeu.
2. Installer aussi le mod CoopFoundry habituel sur cette machine (archive CoopFoundry-...-coihub),
   pour que les greffons (CoopAddons...) soient les memes que chez les joueurs.
3. Extraire cette archive dans le dossier du jeu : on obtient
   ...\Captain of Industry\CoopFoundryServer\CoopFoundryServer.exe
4. Copier la sauvegarde a heberger dans %APPDATA%\Captain of Industry\Saves (ou dans le dossier
   data_root choisi) et indiquer son nom dans server.cfg (save = ...).
5. Editer server.cfg (nom, port, mot de passe, joueurs...), puis lancer start-server.bat.
6. Conseille : verifier d'abord que l'ile et ses mods tournent sur le serveur, dans une invite de
   commandes ouverte dans CoopFoundryServer :  CoopFoundryServer.exe --check-load
   Il charge l'ile, la simule quelques secondes et affiche VERIFICATION REUSSIE ou ECHOUEE.

Les mods utilises par la sauvegarde doivent etre dans le dossier Mods du serveur, identiques a
ceux des joueurs. Les DLC sont charges si Steam est lance sur la machine avec un compte qui les
possede (meme regle que le jeu).

PORTS A OUVRIR (pare-feu Windows du serveur ET box/routeur pour Internet)
- TCP 28080 : connexion des joueurs (indispensable).
- UDP 28080 : les joueurs voient le serveur dans leurs favoris et la recherche reseau local.
(meme numero que "port" dans server.cfg)

REJOINDRE
Dans le jeu : F10 > SERVEURS DEDIES. Taper l'adresse et le port du serveur, "Ajouter cette adresse
aux favoris" : le mod interroge lui-meme le serveur et affiche son etat. Ou "Chercher des serveurs"
(reseau local, favoris et liste Steam), ou
CONNEXION IP DIRECTE avec l'adresse et le port. Si le serveur a un mot de passe, le taper dans le
champ "Mot de passe" avant de rejoindre. La partie se charge des que le premier joueur arrive.

LISTE DES SERVEURS (Internet)
Desactivee par defaut. Avec steam_list = true et public_address rempli, le serveur s'annonce dans
un salon Steam public. ATTENTION : cela garde une session Steam ouverte, le compte apparait "en jeu"
et ne peut pas jouer sur une autre machine. A reserver a un compte dedie au serveur.
Par defaut le serveur n'ouvre aucune session Steam ; il ne contacte Steam que quelques secondes si
la sauvegarde utilise un DLC. Connexions reseau du serveur : le port TCP des joueurs, la recherche
LAN (UDP), et Steam dans les deux cas ci-dessus. Aucun autre service.

COMMANDES
Console du serveur : help, status, speed <n>, pause, resume, save, say <texte>, quit
Chat CoopFoundry (joueurs) : /help /status /speed <n> /pause /resume /save
Si players_can_change_speed = true, les boutons de vitesse du jeu marchent aussi pour les joueurs
(jusqu'a max_speed). La pause reste dans le chat (/pause) : la touche Echap met aussi en pause.
"quit" sauvegarde l'ile dans le dossier Saves avant de s'arreter.

LIMITES CONNUES
- Le mot de passe n'est pas chiffre dans server.cfg ; il ne sert qu'a filtrer qui entre.
- Les mods qui utilisent des fonctions Unity dans leur simulation ne peuvent pas tourner sur le
  serveur ; le serveur refuse alors de charger l'ile en nommant le mod. L'horloge Unity (Time) est
  fournie par le serveur, et les morceaux d'interface demandes par un mod recoivent un objet vide.
  Verifie en 0.7.5 : Gameplay++, Cheat++, WindPower, CargoHelicopter, InfiniteGroundwater,
  KeybindFramework. Avec Cheat++, laisser "garder l'Unity plein" desactive en multijoueur.
- Windows uniquement. Journaux : CoopFoundryServer\logs\.

-------------------------------------------------------------------------------

CoopFoundry - dedicated server (EXPERIMENTAL)

Hosts a Captain of Industry island with nobody playing on the machine and without starting the
game: no window, no graphics card needed. Players join it like a player-hosted game, with the usual
CoopFoundry mod.

SETUP
1. The server machine needs Captain of Industry installed (Steam). The server uses the installed
   game's files; it ships none of them.
2. Also install the usual CoopFoundry mod there (CoopFoundry-...-coihub archive) so its plugins
   (CoopAddons...) match the players'.
3. Extract this archive into the game folder:
   ...\Captain of Industry\CoopFoundryServer\CoopFoundryServer.exe
4. Copy the save to host into %APPDATA%\Captain of Industry\Saves (or your data_root) and put its
   name in server.cfg (save = ...).
5. Edit server.cfg, then run start-server.bat.
6. Recommended: first check that the island and its mods run on the server, from a command prompt
   in CoopFoundryServer:  CoopFoundryServer.exe --check-load

Mods used by the save must be in the server's Mods folder, identical to the players'. DLCs load
when Steam runs on the machine with an account owning them (same rule as the game).

PORTS TO OPEN (server's Windows firewall AND router for Internet)
- TCP 28080: players' connection (required).
- UDP 28080: players see the server in their favourites and the LAN search.
(same number as "port" in server.cfg)

JOINING
In game: F10 > DEDICATED SERVERS. Type the server's address and port, "Add this address to
favourites": the mod asks the server itself and shows its state. Or "Look for servers" (local
network, favourites and Steam list), or DIRECT IP
CONNECTION with address and port. If the server has a password, type it in the "Password" field
before joining. The island loads when the first player arrives.

SERVER LIST (Internet)
Off by default. With steam_list = true and public_address set, the server announces itself in a
public Steam lobby. WARNING: this keeps a Steam session open, the account shows as in game and
cannot play on another machine. Only for an account kept for the server.
By default the server opens no Steam session; it only contacts Steam for a few seconds when the
save uses a DLC. Network connections: the players' TCP port, LAN discovery (UDP), and Steam in the
two cases above. No other service.

COMMANDS
Server console: help, status, speed <n>, pause, resume, save, say <text>, quit
CoopFoundry chat (players): /help /status /speed <n> /pause /resume /save
With players_can_change_speed = true the game's speed buttons work for players too (up to
max_speed). Pausing stays in the chat (/pause): the Escape key pauses as well.
"quit" saves the island into the Saves folder before stopping.

KNOWN LIMITS
- The password is stored in plain text in server.cfg; it only controls who gets in.
- Mods using Unity functions in their simulation cannot run on the server; the server then refuses
  to load the island and names the mod. The Unity clock (Time) is provided by the server, which is
  interface pieces a mod asks for get empty stand-ins. Checked in 0.7.5: Gameplay++, Cheat++,
  WindPower, CargoHelicopter, InfiniteGroundwater, KeybindFramework. With Cheat++, keep "keep Unity
  full" off in multiplayer.
- Windows only. Logs: CoopFoundryServer\logs\.
