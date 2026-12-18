param([switch]$Quiet)
# Builds the CoopFoundry dedicated server into artifacts/server/:
#   CoopFoundryServer.exe       launcher (.NET Framework 4.8) that starts the game's Mono runtime
#   CoopFoundryServer.Core.dll  the server itself: the mod's Session/Link/Wire/GameBridge sources
#                               compiled with COOP_SERVER, plus src/Server/*.cs
#   0Harmony.dll                Harmony 2.4.2, the same file the mod and the game's mods ship
# See src/Server/SERVER-HANDOFF.md for how it works and what is left to do.
$ErrorActionPreference='Stop'
$projectRoot=$PSScriptRoot
$gameRoot=Split-Path $projectRoot -Parent
$managed=Join-Path $gameRoot 'Captain of Industry_Data/Managed'
$out=Join-Path $projectRoot 'artifacts/server'
$null=New-Item -ItemType Directory -Force $out
$sdkLine=(& dotnet --list-sdks | Select-Object -Last 1)
if($sdkLine -notmatch '^([^ ]+) \[(.+)\]$'){throw 'SDK .NET introuvable.'}
$compiler=Join-Path $Matches[2] ($Matches[1]+'/Roslyn/bincore/csc.dll')
$framework='C:/Program Files (x86)/Reference Assemblies/Microsoft/Framework/.NETFramework/v4.8'
if(-not (Test-Path (Join-Path $framework 'mscorlib.dll'))){throw '.NET Framework 4.8 Developer Pack requis.'}
$harmony=Join-Path $projectRoot 'tools/harmony-pardeike/0Harmony.dll'
if(-not (Test-Path $harmony)){throw 'tools/harmony-pardeike/0Harmony.dll introuvable.'}

function Compile($name,$sources,$references,$kind,$extra){
    $argsFile=Join-Path $out ($name+'.rsp')
    $lines=@('/nologo','/langversion:latest','/optimize+','/deterministic+','/nostdlib+','/platform:x64',('/target:'+$kind),('/out:"'+(Join-Path $out $name)+'"'))+$extra
    $lines+=$references|ForEach-Object{'/reference:"'+$_+'"'}
    $lines+=$sources|ForEach-Object{'"'+$_+'"'}
    [IO.File]::WriteAllLines($argsFile,[string[]]$lines)
    & dotnet $compiler ('@'+$argsFile)
    if($LASTEXITCODE -ne 0){throw "Compilation echouee : $name"}
}

$baseRefs=@('mscorlib.dll','System.dll','System.Core.dll')|ForEach-Object{Join-Path $framework $_}

# The mod's sources minus the parts that are Unity front-end only. Plugin.cs is replaced by
# src/Server/ServerPlugin.cs; LiveTest.cs drives the game's UI; CoopCaptainMod.cs is the game's
# mod-loader entry point, which calls into Plugin.
$excluded=@('Plugin.cs','LiveTest.cs','CoopCaptainMod.cs','SteamSelfTest.cs')
$shared=Get-ChildItem (Join-Path $projectRoot 'src/CoopCaptain') -Filter '*.cs'|Where-Object{$excluded -notcontains $_.Name}|ForEach-Object FullName
$server=Get-ChildItem (Join-Path $projectRoot 'src/Server') -Filter '*.cs'|ForEach-Object FullName
$coreRefs=$baseRefs+@(
    (Join-Path $framework 'Facades/netstandard.dll'),
    (Join-Path $managed 'Mafi.dll'),(Join-Path $managed 'Mafi.Core.dll'),(Join-Path $managed 'Mafi.Base.dll'),
    # UnityEngine.CoreModule for UnityEngine.ILogHandler only (ServerAddons); no Unity code runs.
    (Join-Path $managed 'UnityEngine.CoreModule.dll'),
    (Join-Path $managed 'Facepunch.Steamworks.Win64.dll'),
    $harmony)
Compile 'CoopFoundryServer.Core.dll' ($shared+$server) $coreRefs 'exe' @('/define:COOP_SERVER','/nowarn:1701,1702')
Compile 'CoopFoundryServer.exe' @((Join-Path $projectRoot 'src/Server/Launcher/Launcher.cs')) $baseRefs 'exe' @()
Copy-Item $harmony $out -Force
Get-ChildItem $out -Filter '*.rsp'|Remove-Item -Force
if(-not $Quiet){
    Write-Host ''
    Write-Host "Serveur compile dans $out"
    Get-ChildItem $out -File|ForEach-Object{Write-Host ("  {0,-30} {1,10:N0} octets" -f $_.Name,$_.Length)}
}
