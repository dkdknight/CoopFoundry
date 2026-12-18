$ErrorActionPreference='Stop'
$projectRoot=$PSScriptRoot
$artifacts=Join-Path $projectRoot 'artifacts'
$publishing=Join-Path $projectRoot 'publishing'
$bepinex=Join-Path $projectRoot 'tools/BepInEx-5.4.23.5'
$stage=Join-Path $artifacts ('publish-'+[Guid]::NewGuid().ToString('N'))
$pluginDir=Join-Path $stage 'BepInEx/plugins/CoopCaptain'
$coreDir=Join-Path $stage 'BepInEx/core'
$null=New-Item -ItemType Directory -Force $pluginDir,$coreDir
foreach($name in @('CoopCaptain.dll','CoopCaptain.Bootstrap.dll')) {
    $path=Join-Path $artifacts $name
    if(-not (Test-Path $path)){throw "Binaire absent : $name"}
    Copy-Item $path $pluginDir
}
Copy-Item (Join-Path $bepinex 'BepInEx/core/*') $coreDir -Recurse
foreach($name in @('winhttp.dll','doorstop_config.ini','.doorstop_version')) {Copy-Item (Join-Path $bepinex $name) $stage}
Copy-Item (Join-Path $publishing 'readme.txt') (Join-Path $stage 'INSTALLATION-README.txt')
Copy-Item (Join-Path $publishing 'changelog.txt') (Join-Path $stage 'CHANGELOG.txt')
Copy-Item (Join-Path $publishing 'THIRD-PARTY-NOTICES.txt') (Join-Path $stage 'THIRD-PARTY-NOTICES.txt')
$zip=Join-Path $artifacts 'CoopFoundry-0.5.22-beta.zip'
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -Force
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive=[IO.Compression.ZipFile]::OpenRead($zip)
try {
    $names=$archive.Entries | ForEach-Object FullName
    foreach($required in @('winhttp.dll','doorstop_config.ini','BepInEx/plugins/CoopCaptain/CoopCaptain.dll','BepInEx/plugins/CoopCaptain/CoopCaptain.Bootstrap.dll','BepInEx/core/BepInEx.dll','BepInEx/core/0Harmony.dll','INSTALLATION-README.txt')) {
        if($names -notcontains $required){throw "Fichier requis absent : $required"}
    }
    foreach($entry in $archive.Entries) {
        if($entry.FullName -match '(?i)(Mafi.*\.dll|Facepunch.*\.dll|UnityEngine.*\.dll|\.save$|\.part$|live-token|research/)'){throw "Fichier non distribuable : $($entry.FullName)"}
    }
    $archive.Entries | Select-Object FullName,Length
} finally {$archive.Dispose()}
$hash=(Get-FileHash $zip -Algorithm SHA256).Hash
Set-Content (Join-Path $artifacts 'CoopFoundry-0.5.22-beta.sha256.txt') "$hash  CoopFoundry-0.5.22-beta.zip"
Write-Host "Paquet créé : $zip"
Write-Host "SHA-256 : $hash"
