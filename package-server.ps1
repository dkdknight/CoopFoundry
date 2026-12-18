param([string]$Version)
# Third archive: CoopFoundry-<version>-beta-server.zip, everything needed to run a dedicated server.
# Called at the end of package-hub.ps1 with the same version; can also be run on its own.
#
# Layout (extract into the game folder):
#   CoopFoundryServer/CoopFoundryServer.exe      launcher
#   CoopFoundryServer/CoopFoundryServer.Core.dll server
#   CoopFoundryServer/0Harmony.dll               Harmony 2.4.2 (same file as the mod's)
#   CoopFoundryServer/server.cfg, start-server.bat, README-SERVER.txt, THIRD-PARTY-NOTICES.txt
# No game file is shipped: the server runs the installed game's own assemblies and Mono runtime.
$ErrorActionPreference='Stop'
$projectRoot=$PSScriptRoot
$artifacts=Join-Path $projectRoot 'artifacts'
if(-not $Version){$Version=(Get-Content (Join-Path $projectRoot 'publishing/manifest.json') -Raw|ConvertFrom-Json).version}
& (Join-Path $projectRoot 'build-server.ps1') -Quiet
$built=Join-Path $artifacts 'server'
$package=Join-Path $projectRoot 'src/Server/package'

# The server's version must be the client's: the handshake compares them (fingerprint).
$serverVersion=[Reflection.AssemblyName]::GetAssemblyName((Join-Path $built 'CoopFoundryServer.Core.dll')).Version
if(-not ("$serverVersion").StartsWith($Version)){throw "Version du serveur $serverVersion differente du paquet $Version : AssemblyInfo.cs et manifest.json ne concordent pas."}

$stage=Join-Path $artifacts ('server-'+[Guid]::NewGuid().ToString('N'))
$dir=Join-Path $stage 'CoopFoundryServer'
$null=New-Item -ItemType Directory -Force $dir
foreach($name in @('CoopFoundryServer.exe','CoopFoundryServer.Core.dll','0Harmony.dll')){Copy-Item (Join-Path $built $name) $dir}
foreach($name in @('server.cfg','start-server.bat','README-SERVER.txt')){Copy-Item (Join-Path $package $name) $dir}
Copy-Item (Join-Path $projectRoot 'publishing/THIRD-PARTY-NOTICES.txt') $dir

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$name="CoopFoundry-$Version-beta-server.zip"
$zip=Join-Path $artifacts $name
if(Test-Path $zip){Remove-Item $zip -Force}
$prefix=(Join-Path $stage '')
$out=[IO.Compression.ZipFile]::Open($zip,[IO.Compression.ZipArchiveMode]::Create)
try{
    foreach($file in Get-ChildItem $stage -Recurse -File|Sort-Object FullName){
        $entry=$file.FullName.Substring($prefix.Length).Replace([char]92,'/')
        $null=[IO.Compression.ZipFileExtensions]::CreateEntryFromFile($out,$file.FullName,$entry,[IO.Compression.CompressionLevel]::Optimal)
    }
}finally{$out.Dispose()}

$archive=[IO.Compression.ZipFile]::OpenRead($zip)
try{
    $names=@($archive.Entries|ForEach-Object FullName)
    foreach($required in @('CoopFoundryServer/CoopFoundryServer.exe','CoopFoundryServer/CoopFoundryServer.Core.dll',
        'CoopFoundryServer/0Harmony.dll','CoopFoundryServer/server.cfg','CoopFoundryServer/README-SERVER.txt')){
        if($names -notcontains $required){throw "Fichier requis absent : $required"}
    }
    foreach($entry in $names){
        if(-not $entry.StartsWith('CoopFoundryServer/')){throw "Entree hors du dossier racine : $entry"}
        if($entry -match '(?i)(Mafi.*\.dll|UnityEngine.*\.dll|Facepunch.*\.dll|mono-2\.0|\.save$|live-token)'){throw "Fichier non distribuable : $entry"}
    }
    $count=$names.Count
}finally{$archive.Dispose()}
Remove-Item $stage -Recurse -Force
$hash=(Get-FileHash $zip -Algorithm SHA256).Hash
Set-Content (Join-Path $artifacts ($name -replace '\.zip$','.sha256.txt')) "$hash  $name"
Write-Host ''
Write-Host "$name - serveur dedie"
Write-Host ("  {0} entrees, {1:N2} Mo" -f $count,((Get-Item $zip).Length/1MB))
Write-Host "  SHA-256 : $hash"
