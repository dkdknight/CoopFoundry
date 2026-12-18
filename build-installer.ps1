$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$artifacts = Join-Path $projectRoot 'artifacts'
$bepinex = Join-Path $projectRoot 'tools/BepInEx-5.4.23.5'
$null = New-Item -ItemType Directory -Force $artifacts

foreach ($name in @('CoopCaptain.dll', 'CoopCaptain.Bootstrap.dll')) {
    if (-not (Test-Path (Join-Path $artifacts $name))) { throw "$name absent. Lancez build.ps1 d'abord." }
}

$sdkLine = (& dotnet --list-sdks | Select-Object -Last 1)
if ($sdkLine -notmatch '^([^ ]+) \[(.+)\]$') { throw 'SDK .NET introuvable.' }
$compiler = Join-Path $Matches[2] ($Matches[1] + '/Roslyn/bincore/csc.dll')
$framework = 'C:/Program Files (x86)/Reference Assemblies/Microsoft/Framework/.NETFramework/v4.8'
if (-not (Test-Path (Join-Path $framework 'mscorlib.dll'))) { throw '.NET Framework 4.8 Developer Pack requis.' }

# The payload is exactly what must sit next to the game executable, and nothing else. Earlier
# versions shipped the mod's documentation and a copy of Harmony here too, where two of those names
# are also the game's own: copying them over the game folder replaced the game's Harmony with an
# older one, and the game's own call into it then failed, taking every other mod down with it.
$stage = Join-Path $artifacts ('payload-' + [Guid]::NewGuid().ToString('N'))
$coreDir = Join-Path $stage 'BepInEx/core'
$pluginDir = Join-Path $stage 'BepInEx/plugins/CoopFoundry'
$null = New-Item -ItemType Directory -Force $coreDir, $pluginDir
Copy-Item (Join-Path $bepinex 'BepInEx/core/*') $coreDir -Recurse
foreach ($name in @('CoopCaptain.dll', 'CoopCaptain.Bootstrap.dll')) { Copy-Item (Join-Path $artifacts $name) $pluginDir }
foreach ($name in @('winhttp.dll', 'doorstop_config.ini', '.doorstop_version')) { Copy-Item (Join-Path $bepinex $name) $stage }

# Backup copies of the build dependency have no business inside a player's game folder.
Get-ChildItem $stage -Recurse -File -Force -Include '*.bak' | Remove-Item -Force

# Refuse to carry a file whose name is one the game ships. This is the defect that caused the bug
# report, expressed as a check rather than as a comment, so that it cannot come back quietly.
# The list is written out rather than read from the game folder next door: a developer's game folder
# already holds files left by earlier installs, so it would report our own leftovers as collisions
# and stay silent on a real one whose game file had already been replaced.
$reserved = @('0Harmony.dll', 'changelog.txt', 'UnityPlayer.dll', 'UnityCrashHandler64.exe', 'Captain of Industry.exe')
foreach ($file in Get-ChildItem $stage -File -Force) {
    if ($reserved -contains $file.Name) { throw "La charge utile contient $($file.Name), qui est un fichier du jeu." }
}

$payload = Join-Path $artifacts 'payload.zip'
if (Test-Path $payload) { Remove-Item $payload -Force }
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$prefix = (Join-Path $stage '')
$zip = [IO.Compression.ZipFile]::Open($payload, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in Get-ChildItem -LiteralPath $stage -Recurse -File -Force | Sort-Object FullName) {
        $entry = $file.FullName.Substring($prefix.Length).Replace([char]92, '/')
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $zip.Dispose() }
Remove-Item $stage -Recurse -Force

$out = Join-Path $artifacts 'CoopFoundryInstaller.exe'
$refs = @('mscorlib.dll', 'System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll') |
    ForEach-Object { Join-Path $framework $_ }
$rsp = Join-Path $artifacts 'CoopFoundryInstaller.rsp'
$lines = @('/nologo', '/langversion:latest', '/optimize+', '/deterministic+', '/nostdlib+', '/target:winexe',
    ('/out:"' + $out + '"'), ('/resource:"' + $payload + '",payload.zip'))
$lines += $refs | ForEach-Object { '/reference:"' + $_ + '"' }
$lines += '"' + (Join-Path $projectRoot 'src/Installer/Installer.cs') + '"'
[IO.File]::WriteAllLines($rsp, [string[]]$lines)
& dotnet $compiler ('@' + $rsp)
if ($LASTEXITCODE -ne 0) { throw 'Compilation de l''installeur echouee.' }
Remove-Item $payload -Force

$size = [Math]::Round((Get-Item $out).Length / 1MB, 2)
Write-Host "Installeur compile : $out ($size Mo)"
Write-Host ("SHA-256 : " + (Get-FileHash $out -Algorithm SHA256).Hash)
