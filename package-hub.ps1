$ErrorActionPreference='Stop'
$projectRoot=$PSScriptRoot
$artifacts=Join-Path $projectRoot 'artifacts'
$publishing=Join-Path $projectRoot 'publishing'
$bepinex=Join-Path $projectRoot 'tools/BepInEx-5.4.23.5'
$version='0.7.17'
$stage=Join-Path $artifacts ('hub-'+[Guid]::NewGuid().ToString('N'))
$modDir=Join-Path $stage 'CoopFoundry'
$null=New-Item -ItemType Directory -Force $modDir

# The installer carries its own copy of the mod, so it is rebuilt here, every time, from the DLL
# being packaged. It used to be taken as found: 0.7.3 and 0.7.4 shipped the 0.7.2 installer, which
# put 0.7.2 back on every machine it ran on.
& (Join-Path $PSScriptRoot 'build-installer.ps1')
if($LASTEXITCODE -and $LASTEXITCODE -ne 0){throw 'build-installer.ps1 a echoue.'}
$installer=Join-Path $artifacts 'CoopFoundryInstaller.exe'
if(-not (Test-Path $installer)){throw 'CoopFoundryInstaller.exe absent.'}
if((Get-Item $installer).LastWriteTime -lt (Get-Item (Join-Path $artifacts 'CoopCaptain.dll')).LastWriteTime){throw 'Installeur plus ancien que CoopCaptain.dll : refus de l''emballer.'}

# Files expected by the official upload validator.
Copy-Item (Join-Path $publishing 'manifest.json') $modDir
Copy-Item (Join-Path $artifacts 'CoopCaptain.dll') $modDir
# Harmony 2.4.2, the build every other Captain of Industry mod ships, byte for byte.
#
# The game loads each mod folder's own 0Harmony.dll in turn, and because these assemblies are not
# strong-named, the first one loaded answers for every mod after it. Shipping HarmonyX 2.9 here -
# BepInEx's fork - meant that whenever load order put CoopFoundry first, every later mod ran against
# a Harmony three years older than the one it was built for, and any method added since was simply
# missing. That is what stopped other players' saves from loading. Matching the ecosystem removes
# the question entirely: whichever copy wins, it is the same file.
#
# BepInEx/core/0Harmony.dll stays HarmonyX and is untouched - BepInEx does not run on anything else.
$pardeike=Join-Path $projectRoot 'tools/harmony-pardeike/0Harmony.dll'
if(-not (Test-Path $pardeike)){throw 'tools/harmony-pardeike/0Harmony.dll absent.'}
$expected='77E6901ECC606AEC66C2A972782A3779E4F50C037D2D165EB7ECECDD4D8F794D'
$actual=(Get-FileHash $pardeike -Algorithm SHA256).Hash
if($actual -ne $expected){throw "Harmony livre inattendu : $actual"}
Copy-Item $pardeike $modDir
foreach($name in @('readme.txt','changelog.txt','thumbnail.png','THIRD-PARTY-NOTICES.txt')) {Copy-Item (Join-Path $publishing $name) $modDir}

# Two ways in, both supported. The program carries the preloader inside itself, writes only into
# BepInEx plus the three Doorstop files, and keeps a record of what it wrote so that it can undo it.
Copy-Item $installer $modDir

# The same payload, loose, for players who would rather copy files than run an unsigned program -
# and for anyone whose antivirus objects to one. It sits in its own folder: what makes an install
# safe is not the method but what lands next to the game executable, and this way the answer to
# "what do I copy" is "everything in this folder", with nothing in it that the game also ships.
$manual=Join-Path $modDir 'Manual-install'
$coreDir=Join-Path $manual 'BepInEx/core'
$pluginDir=Join-Path $manual 'BepInEx/plugins/CoopFoundry'
$null=New-Item -ItemType Directory -Force $coreDir,$pluginDir
Copy-Item (Join-Path $bepinex 'BepInEx/core/*') $coreDir -Recurse
foreach($name in @('CoopCaptain.dll','CoopCaptain.Bootstrap.dll')) {Copy-Item (Join-Path $artifacts $name) $pluginDir}
foreach($name in @('winhttp.dll','doorstop_config.ini','.doorstop_version')) {Copy-Item (Join-Path $bepinex $name) $manual}
Copy-Item (Join-Path $publishing 'manual-install-readme.txt') (Join-Path $manual 'READ-ME-FIRST.txt')
Get-ChildItem $manual -Recurse -File -Force | Where-Object Name -like '*.bak' | Remove-Item -Force

# Earlier versions put that payload at the top of the mod folder, and the readme said to copy the
# whole folder over the game installation - which replaced the game's own changelog.txt, the file it
# reads its version from, with ours. Kept as a check rather than as a comment.
foreach($name in @('winhttp.dll','doorstop_config.ini','.doorstop_version','BepInEx')){
    if(Test-Path (Join-Path $modDir $name)){throw "La charge utile du prechargeur ne doit pas etre a la racine du mod : $name"}
}
# The list is written out rather than read from the game folder next door. A developer's game folder
# is the worst possible reference: ours already held files left by earlier CoopFoundry installs, so
# the check first failed on a file of our own and would have passed on a real collision once the
# game's file had been replaced.
$gameOwned=@('Captain of Industry.exe','UnityCrashHandler64.exe','UnityPlayer.dll','changelog.txt','0Harmony.dll')
foreach($file in Get-ChildItem $manual -File -Force){
    if($gameOwned -contains $file.Name){
        throw "Installation manuelle : $($file.Name) ecraserait un fichier du jeu."
    }
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$stagePrefix=(Join-Path $stage '')
$allFiles=Get-ChildItem -LiteralPath $stage -Recurse -File -Force | Sort-Object FullName

function Build-Archive($zip,$withInstaller) {
    # Entries are written by hand: on Windows PowerShell 5.1 both Compress-Archive and
    # ZipFile::CreateFromDirectory emit backslash separators, which breaks the single-root-folder
    # rule the upload validator applies. Sorting also keeps the archive reproducible.
    if(Test-Path $zip){Remove-Item $zip -Force}
    $out=[IO.Compression.ZipFile]::Open($zip,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach($file in $allFiles) {
            if(-not $withInstaller -and $file.Name -eq 'CoopFoundryInstaller.exe'){continue}
            $name=$file.FullName.Substring($stagePrefix.Length).Replace([char]92,'/')
            $null=[IO.Compression.ZipFileExtensions]::CreateEntryFromFile($out,$file.FullName,$name,[IO.Compression.CompressionLevel]::Optimal)
        }
    } finally {$out.Dispose()}

    $archive=[IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $entries=@($archive.Entries)
        if($entries.Count -eq 0){throw 'Archive vide.'}
        foreach($entry in $entries){
            if($entry.FullName.IndexOf([char]92) -ge 0){throw "Separateur invalide dans l'archive : $($entry.FullName)"}
            if(-not $entry.FullName.StartsWith('CoopFoundry/')){throw "Entree hors du dossier racine : $($entry.FullName)"}
        }
        $names=$entries | ForEach-Object FullName
        $required=@('CoopFoundry/manifest.json','CoopFoundry/CoopCaptain.dll','CoopFoundry/0Harmony.dll','CoopFoundry/thumbnail.png',
            'CoopFoundry/Manual-install/READ-ME-FIRST.txt','CoopFoundry/Manual-install/winhttp.dll',
            'CoopFoundry/Manual-install/BepInEx/plugins/CoopFoundry/CoopCaptain.dll',
            'CoopFoundry/Manual-install/BepInEx/core/0Harmony.dll')
        if($withInstaller){$required+='CoopFoundry/CoopFoundryInstaller.exe'}
        foreach($name in $required){
            if($names -notcontains $name){throw "Fichier requis absent : $name"}
        }
        # The mod site rejects an archive containing any .exe, so the upload build must have none at
        # all - not merely be missing the installer. Checked rather than trusted: everything a player
        # needs is in Manual-install, so dropping the program costs that build nothing.
        if(-not $withInstaller){
            $exes=$names | Where-Object { $_.ToLower().EndsWith('.exe') }
            if($exes){throw "Build sans installeur : executable present -> $($exes -join ', ')"}
        }
        # The top of the mod folder must stay safe to copy anywhere: a player who skips the readme
        # and drops it over their game must not be able to replace a file the game ships.
        foreach($banned in @('CoopFoundry/winhttp.dll','CoopFoundry/doorstop_config.ini','CoopFoundry/.doorstop_version')) {
            if($names -contains $banned){throw "Fichier qui ecraserait le jeu : $banned"}
        }
        $entries.Count
    } finally {$archive.Dispose()}
}

$builds=@(
    @{ Name="CoopFoundry-$version-beta-coihub.zip";       Installer=$true;  Label='partage direct (avec installeur)' },
    @{ Name="CoopFoundry-$version-beta-coihub-noexe.zip"; Installer=$false; Label='upload sur le site (sans executable)' }
)
foreach($build in $builds){
    $zip=Join-Path $artifacts $build.Name
    $count=Build-Archive $zip $build.Installer
    $hash=(Get-FileHash $zip -Algorithm SHA256).Hash
    Set-Content (Join-Path $artifacts ($build.Name -replace '\.zip$','.sha256.txt')) "$hash  $($build.Name)"
    Write-Host ""
    Write-Host ("{0} - {1}" -f $build.Name,$build.Label)
    Write-Host ("  {0} entrees, {1:N2} Mo" -f $count,((Get-Item $zip).Length/1MB))
    Write-Host ("  SHA-256 : {0}" -f $hash)
}
Remove-Item $stage -Recurse -Force
Write-Host ""
Write-Host ("Harmony du mod (vu par les autres mods) : " + [Reflection.AssemblyName]::GetAssemblyName($pardeike).Version)
Write-Host ("Harmony de BepInEx (interne, inchange) : " + [Reflection.AssemblyName]::GetAssemblyName((Join-Path $bepinex 'BepInEx/core/0Harmony.dll')).Version)

# Third archive: the dedicated server, same version (see package-server.ps1 and src/Server/SERVER-HANDOFF.md).
& (Join-Path $projectRoot 'package-server.ps1') -Version $version
