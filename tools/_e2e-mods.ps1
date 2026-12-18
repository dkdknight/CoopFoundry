param([string]$Save,[int]$TimeoutMinutes=12,[switch]$Soak)
# End-to-end test of the dedicated server with a REAL game client.
#
# Starts artifacts/server/CoopFoundryServer.exe with --live-test-host on port 28081 (the LiveTest
# port, keyed with artifacts/live-token.txt), then the game with --coop-live-test=client, which joins
# it, receives the island, exchanges commands, builds and demolishes, injects a divergence and must
# be repaired by the server. PASS = artifacts/live-client/result.txt starts with "PASS".
#
# The client uses its own data folder (artifacts/live-client), not the player's profile. The server
# gets a throw-away data folder under artifacts/server-e2e with an EMPTY Mods folder, matching the
# client's (the Mods folder is part of the compatibility fingerprint). The client mod that runs is
# the one INSTALLED in BepInEx/plugins/CoopFoundry: it must be the same version as the server.
# Run build-server.ps1 first.
$ErrorActionPreference='Stop'
$projectRoot=Split-Path $PSScriptRoot -Parent
$gameRoot=Split-Path $projectRoot -Parent
$artifacts=Join-Path $projectRoot 'artifacts'
if(-not $Save){$Save=Get-ChildItem (Join-Path $env:APPDATA 'Captain of Industry/Saves') -Filter '*.save' -Recurse|Sort-Object LastWriteTime|Select-Object -First 1 -ExpandProperty FullName}
$work=Join-Path $artifacts 'server-e2e'
$srv=Join-Path $work 'CoopFoundryServer'
$data=Join-Path $work 'appdata/Captain of Industry'
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
$null=New-Item -ItemType Directory -Force $srv,(Join-Path $data 'Saves'),(Join-Path $data 'Mods')
Copy-Item (Join-Path $artifacts 'server/*') $srv
Copy-Item $Save (Join-Path $data 'Saves/island.save')
Copy-Item (Join-Path $env:APPDATA 'Captain of Industry/Mods/*') (Join-Path $data 'Mods') -Recurse -Force
$mori=Join-Path $env:APPDATA 'Captain of Industry/Mori++ Saved settings'; if(Test-Path $mori){Copy-Item $mori $data -Recurse -Force}
@(
 "game_root = $gameRoot","data_root = $data","save = island","port = 28081","max_players = 2",
 "steam_dlc_check = false","token_file = $(Join-Path $artifacts 'live-token.txt')"
)|Set-Content (Join-Path $srv 'server.cfg') -Encoding UTF8
$client=Join-Path $artifacts 'live-client'
Remove-Item (Join-Path $client 'result.txt'),(Join-Path $client 'progress.txt') -ErrorAction SilentlyContinue
Write-Host "Ile de test : $Save"
$server=Start-Process (Join-Path $srv 'CoopFoundryServer.exe') -ArgumentList $(if($Soak){'--live-test-soak'}else{'--live-test-host'}) -WorkingDirectory $srv `
    -RedirectStandardOutput (Join-Path $work 'server-out.txt') -RedirectStandardError (Join-Path $work 'server-err.txt') -PassThru -NoNewWindow
# The server checks the island before it opens its port; wait for that, not for a fixed delay.
$out=Join-Path $work 'server-out.txt'
$openBy=(Get-Date).AddMinutes(5)
while((Get-Date) -lt $openBy -and -not $server.HasExited -and -not ((Test-Path $out) -and (Select-String -Path $out -Pattern 'ouvert sur' -Quiet))){Start-Sleep 2}
$game=Start-Process (Join-Path $gameRoot 'Captain of Industry.exe') -ArgumentList $(if($Soak){'--coop-live-test=client-soak'}else{'--coop-live-test=client'}) -WorkingDirectory $gameRoot -PassThru
$deadline=(Get-Date).AddMinutes($TimeoutMinutes)
$result=Join-Path $client 'result.txt'
while(-not (Test-Path $result) -and (Get-Date) -lt $deadline -and -not $server.HasExited){Start-Sleep 3}
Start-Sleep 5
if(-not $game.HasExited){Stop-Process $game -Force -ErrorAction SilentlyContinue}
if(-not $server.HasExited){Stop-Process $server -Force -ErrorAction SilentlyContinue}
Write-Host ''
Write-Host '--- serveur (fin) ---'; Get-Content (Join-Path $work 'server-out.txt') -Encoding UTF8 -Tail 25
Write-Host '--- client ---'; Get-Content (Join-Path $client 'progress.txt') -ErrorAction SilentlyContinue -Tail 25
$text=if(Test-Path $result){Get-Content $result -Raw}else{'FAIL: pas de resultat (delai depasse ou serveur arrete)'}
Write-Host ''; Write-Host "RESULTAT : $text"
if($text -notmatch '^PASS'){exit 1}
