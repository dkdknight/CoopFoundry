param([switch]$Install,[switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$gameRoot = Split-Path $projectRoot -Parent
$managed = Join-Path $gameRoot 'Captain of Industry_Data/Managed'
$artifacts = Join-Path $projectRoot 'artifacts'
$null = New-Item -ItemType Directory -Force $artifacts
$sdkLine = (& dotnet --list-sdks | Select-Object -Last 1)
if ($sdkLine -notmatch '^([^ ]+) \[(.+)\]$') { throw 'SDK .NET introuvable.' }
$compiler = Join-Path $Matches[2] ($Matches[1] + '/Roslyn/bincore/csc.dll')
$framework = 'C:/Program Files (x86)/Reference Assemblies/Microsoft/Framework/.NETFramework/v4.8'
if (-not (Test-Path (Join-Path $framework 'mscorlib.dll'))) { throw '.NET Framework 4.8 Developer Pack requis.' }
$harmonyRoot = Join-Path $projectRoot 'tools/BepInEx-5.4.23.5/BepInEx/core'
if (-not (Test-Path (Join-Path $harmonyRoot '0Harmony.dll'))) { throw 'La dépendance de compilation 0Harmony.dll est introuvable.' }

# CoopCaptain.dll is compiled against Harmony 2.4.2 - the build every other Captain of Industry mod
# ships, and now the one CoopFoundry ships too - rather than against the HarmonyX fork BepInEx
# bundles. At runtime it has to work with whichever of the two the game happened to load first, so
# it must only use what both provide, and compiling against the stricter of the two is what proves
# that. HarmonyX deprecates UnpatchAll(id) as an error, which no pragma can suppress; Harmony 2.4.2
# treats it as the ordinary API, and the method exists in both.
$modHarmony = Join-Path $projectRoot 'tools/harmony-pardeike/0Harmony.dll'
if (-not (Test-Path $modHarmony)) { throw 'tools/harmony-pardeike/0Harmony.dll est introuvable.' }
function Compile-Project($name, $sources, $references, $kind) {
    $out = Join-Path $artifacts $name
    $argsFile = Join-Path $artifacts ($name + '.rsp')
    $lines = @('/nologo', '/langversion:latest', '/optimize+', '/deterministic+', '/nostdlib+', ('/target:' + $kind), ('/out:"' + $out + '"'))
    $lines += $references | ForEach-Object { '/reference:"' + $_ + '"' }
    $lines += $sources | ForEach-Object { '"' + $_ + '"' }
    [IO.File]::WriteAllLines($argsFile, [string[]]$lines)
    & dotnet $compiler ('@' + $argsFile)
    if ($LASTEXITCODE -ne 0) { throw "Compilation échouée : $name" }
}
$baseRefs = @('mscorlib.dll','System.dll','System.Core.dll') | ForEach-Object { Join-Path $framework $_ }
$gameRefs = Get-ChildItem -LiteralPath $managed -Filter '*.dll' | Where-Object { $_.Name -like 'Mafi*' -or $_.Name -like 'UnityEngine*' } | ForEach-Object FullName
$gameRefs += Join-Path $managed 'Facepunch.Steamworks.Win64.dll'
$gameRefs += Join-Path $framework 'Facades/netstandard.dll'
$gameRefs += $modHarmony
$sources = Get-ChildItem (Join-Path $projectRoot 'src/CoopCaptain') -Filter '*.cs' | ForEach-Object FullName
Compile-Project 'CoopCaptain.dll' $sources ($baseRefs + $gameRefs) 'library'
$bootstrapSources = Get-ChildItem (Join-Path $projectRoot 'src/Bootstrap') -Filter '*.cs' | ForEach-Object FullName
$bootstrapRefs = $baseRefs + @(
    (Join-Path $harmonyRoot 'BepInEx.dll'),
    (Join-Path $managed 'netstandard.dll'),
    (Join-Path $managed 'UnityEngine.dll'),
    (Join-Path $managed 'UnityEngine.CoreModule.dll'),
    (Join-Path $artifacts 'CoopCaptain.dll')
)
Compile-Project 'CoopCaptain.Bootstrap.dll' $bootstrapSources $bootstrapRefs 'library'
if (-not $SkipTests) {
    $testSources = @('tests/Program.cs','src/CoopCaptain/Wire.cs','src/CoopCaptain/Command.cs','src/CoopCaptain/Link.cs','src/CoopCaptain/Failures.cs','src/CoopCaptain/ExternalState.cs','src/CoopCaptain/Text.cs','src/CoopCaptain/Dedicated.cs','src/CoopCaptain/SteamLobbyBridge.cs','src/CoopCaptain/SteamPresence.cs','src/CoopCaptain/ServerListing.cs','src/CoopCaptain/ServerPassword.cs','src/CoopCaptain/DirectInvite.cs','src/CoopCaptain/LanDiscovery.cs','src/CoopCaptain/SteamRelayStream.cs') | ForEach-Object { Join-Path $projectRoot $_ }
    $steamworks=Join-Path $managed 'Facepunch.Steamworks.Win64.dll'
    $testRefs=$baseRefs+$steamworks
    Compile-Project 'CoopCaptain.Tests.exe' $testSources $testRefs 'exe'
    Copy-Item -LiteralPath $steamworks -Destination $artifacts -Force
    & (Join-Path $artifacts 'CoopCaptain.Tests.exe')
    if ($LASTEXITCODE -ne 0) { throw 'Tests échoués.' }
} else { Write-Host "Tests ignores a la demande de l'utilisateur." }
# Le dossier que le jeu charge reellement. L'ancienne cible etait
# %APPDATA%\Captain of Industry\Mods\CoopCaptain, qui n'existe pas : une
# installation y allait dans le vide et le jeu continuait de charger l'ancienne
# version sans que rien ne s'en plaigne.
$pluginDir = Join-Path $gameRoot 'BepInEx/plugins/CoopFoundry'
$livePlugin = Join-Path $pluginDir 'CoopCaptain.dll'
$builtPlugin = Join-Path $artifacts 'CoopCaptain.dll'

if ($Install) {
    $null = New-Item -ItemType Directory -Force $pluginDir
    Copy-Item -LiteralPath $builtPlugin -Destination $pluginDir -Force
    Copy-Item -LiteralPath (Join-Path $artifacts 'CoopCaptain.Bootstrap.dll') -Destination $pluginDir -Force
    Write-Host "Mod installé dans $pluginDir"
}

# Verification systematique : ce que le jeu chargera au prochain lancement est-il
# ce qui vient d'etre compile ? Sans cela, une session de test peut se derouler
# entierement sur la version precedente, et ses journaux ne le disent qu'a qui
# pense a lire le numero de version en premiere ligne.
if (Test-Path -LiteralPath $livePlugin) {
    $builtHash = (Get-FileHash -LiteralPath $builtPlugin -Algorithm SHA256).Hash
    $liveHash  = (Get-FileHash -LiteralPath $livePlugin  -Algorithm SHA256).Hash
    if ($builtHash -ne $liveHash) {
        Write-Host ''
        Write-Host 'ATTENTION : le jeu ne chargera PAS cette compilation.' -ForegroundColor Yellow
        Write-Host "  compile  $builtPlugin" -ForegroundColor Yellow
        Write-Host "  installe $livePlugin" -ForegroundColor Yellow
        Write-Host "  installe le $((Get-Item -LiteralPath $livePlugin).LastWriteTime)" -ForegroundColor Yellow
        Write-Host '  Relancer avec -Install, ou installer l archive, avant de tester.' -ForegroundColor Yellow
    } else {
        Write-Host "Le jeu chargera bien cette compilation ($pluginDir)."
    }
} else {
    Write-Host "Aucun greffon installé dans $pluginDir ; rien ne sera charge par le jeu."
}
