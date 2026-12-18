Lib.Harmony 2.4.2, build net48, tel que publie sur NuGet.
SHA-256 : 77E6901ECC606AEC66C2A972782A3779E4F50C037D2D165EB7ECECDD4D8F794D

C'est le fichier EXACT que livrent les autres mods Captain of Industry
(verifie sur keybind-framework, cheat-plus-plus, gameplay-plus-plus et
CargoHelicopter : meme empreinte).

Il est livre dans le dossier du mod CoopFoundry a la place de HarmonyX 2.9.
Le jeu charge le 0Harmony.dll de chaque mod a tour de role, et le premier
charge l'emporte pour tous les suivants. Livrer HarmonyX 2.9 revenait donc
a imposer notre fork a un autre mod si l'ordre nous mettait en premier, et
les methodes ajoutees apres 2.9 manquaient alors a ce mod.

Ne pas confondre avec BepInEx/core/0Harmony.dll, qui reste HarmonyX 2.9 :
BepInEx en a besoin et ne fonctionne pas avec autre chose.
