MANUAL INSTALLATION / INSTALLATION MANUELLE
CoopFoundry Multiplayer

────────────────────────────────────────────────────────────────────────
ENGLISH

Copy the CONTENTS of this folder into the Captain of Industry installation
folder - the one holding "Captain of Industry.exe". Four things go there:

    BepInEx\                 (folder)
    winhttp.dll
    doorstop_config.ini
    .doorstop_version        (enable "Hidden items" in Explorer to see it)

That is all CoopFoundry needs next to the game. Do NOT copy the files from
the folder above this one - manifest.json, 0Harmony.dll, readme.txt,
changelog.txt, thumbnail.png. Two of those names belong to the game, and
replacing them stops every other mod you have from loading.

If BepInEx is already installed for another mod, copy only
BepInEx\plugins\CoopFoundry\ and leave BepInEx\core\ alone.

TO UNINSTALL
Delete the four items listed above. BepInEx\ may also hold other mods you
installed - in that case delete only BepInEx\plugins\CoopFoundry\ and the
three loose files.

Or use CoopFoundryInstaller.exe, which records what it writes and removes
exactly that.

────────────────────────────────────────────────────────────────────────
FRANÇAIS

Copiez le CONTENU de ce dossier dans le dossier d'installation de Captain
of Industry, celui qui contient « Captain of Industry.exe ». Quatre choses
y vont :

    BepInEx\                 (dossier)
    winhttp.dll
    doorstop_config.ini
    .doorstop_version        (activez « Éléments masqués » pour le voir)

C'est tout ce dont CoopFoundry a besoin à côté du jeu. Ne copiez PAS les
fichiers du dossier au-dessus de celui-ci : manifest.json, 0Harmony.dll,
readme.txt, changelog.txt, thumbnail.png. Deux de ces noms sont ceux de
fichiers du jeu, et les remplacer empêche tous vos autres mods de se
charger.

Si BepInEx est déjà installé pour un autre mod, copiez uniquement
BepInEx\plugins\CoopFoundry\ et ne touchez pas à BepInEx\core\.

POUR DÉSINSTALLER
Supprimez les quatre éléments ci-dessus. BepInEx\ peut aussi contenir
d'autres mods : dans ce cas ne supprimez que BepInEx\plugins\CoopFoundry\
et les trois fichiers isolés.

Ou utilisez CoopFoundryInstaller.exe, qui note ce qu'il écrit et ne retire
que cela.
