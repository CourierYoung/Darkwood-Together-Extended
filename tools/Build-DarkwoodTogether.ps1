<#
.SYNOPSIS
Build the multiplayer plugin and its Windows x64 installer without changing the game.
.DESCRIPTION
Use PowerShell 7 on Windows with the .NET SDK, .NET Framework 4.x and a local
Darkwood 1.4.2 installation. BepInExDir is the extracted BepInEx 5.4.23.6 x64
root containing winhttp.dll and BepInEx/core. It defaults to the game folder.
Use the .NET 10.0.405 SDK for 2.3.15. To include Chinese, supply the separate
UTF-8 translation packs in assets/Localization before building. The game uses
zh-CN.json. Setup uses Setup.zh-CN.tsv with one English key and one translation
per line, separated by a tab. Represent line breaks with \n in both columns.
.EXAMPLE
./tools/Build-DarkwoodTogether.ps1 -GameDir $env:DARKWOOD_DIR
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GameDir,
    [string]$BepInExDir = $GameDir,
    [string]$DotnetPath = 'dotnet',
    [string]$OutputDir = (Join-Path $PSScriptRoot '..\artifacts')
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$project = Split-Path $PSScriptRoot
$setupDir = Join-Path $project 'src\Setup'
$runtime = (Get-Item -LiteralPath $BepInExDir).FullName
$game = (Get-Item -LiteralPath $GameDir).FullName
$managed = Join-Path $game 'Darkwood_Data\Managed'
$core = Join-Path $runtime 'BepInEx\core'
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
foreach ($inputDir in $game, $runtime, "$project\src", "$project\assets") {
    if (($destination.TrimEnd('\') + '\').StartsWith($inputDir.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose an output directory outside the game, runtime and source directories.'
    }
}
$utf8 = [Text.UTF8Encoding]::new($false)
$build = Join-Path $destination 'obj'
$plugin = Join-Path $destination 'DarkwoodTogether.dll'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$sdks = @(& $DotnetPath --list-sdks | ForEach-Object {
    if ($_ -match '^(\d+\.\d+\.\d+) \[(.+)\]$' -and [version]$Matches[1] -ge [version]'8.0.0') {
        [PSCustomObject]@{
            Version = [version]$Matches[1]
            File = Join-Path $Matches[2] ($Matches[1] + '\Roslyn\bincore\csc.dll')
        }
    }
} | Sort-Object Version -Descending)
if (!$sdks.Count) { throw 'Install the .NET SDK (10.0.405 recommended).' }
$sdk = $sdks | Where-Object { $_.Version -eq [version]'10.0.405' } | Select-Object -First 1
if (!$sdk) {
    $sdk = $sdks[0]
    Write-Warning "Using SDK $($sdk.Version). All players must use the same plugin build."
}

function Read-Digest([string]$file) {
    (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
}

function Invoke-Compiler([string]$name, [string[]]$options) {
    $rsp = Join-Path $build "$name.rsp"
    $common = @('/nostdlib+', '/deterministic+', '/debug-', '/langversion:latest',
        '/utf8output', '/nologo', '/optimize+')
    [IO.File]::WriteAllLines($rsp, [string[]]($common + $options), $utf8)
    & $DotnetPath $sdk.File /noconfig "@$rsp"
    if ($LASTEXITCODE -ne 0) { throw "$name compilation failed." }
}

# Only the loader files listed here and the plugin can enter the installer.
$files = [ordered]@{}
foreach ($line in Get-Content -LiteralPath "$setupDir\Runtime.sha256") {
    if ($line -notmatch '^([0-9A-F]{64})  ((?:BepInEx/core/)?[\w.-]+)$') { throw 'Invalid runtime list.' }
    $expected, $name = $Matches[1], $Matches[2]
    $file = Join-Path $runtime $name
    if ((Read-Digest $file) -ne $expected) { throw "BepInEx 5.4.23.6 x64 mismatch at $name" }
    $files.Add($name, $file)
}
if ($files.Count -ne 9) { throw 'Expected nine loader files.' }

[void][IO.Directory]::CreateDirectory($build)
$refs = @(Get-ChildItem -LiteralPath $managed -Filter 'UnityEngine*.dll' -File | ForEach-Object FullName)
$refs += @('mscorlib', 'System', 'System.Core', 'System.Xml', 'System.IO.Compression',
    'System.Runtime.Serialization', 'netstandard', 'Assembly-CSharp', 'Assembly-CSharp-firstpass',
    'Rewired_Core', 'Newtonsoft.Json', 'com.rlabrecque.steamworks.net' | ForEach-Object { "$managed\$_.dll" })
$refs += @("$core\0Harmony.dll", "$core\BepInEx.dll")
$options = @('/target:library', ('/out:"' + $plugin + '"'), '/nullable:enable', '/define:TOGETHER')
$options += @($refs | ForEach-Object { '/reference:"' + $_ + '"' })
foreach ($cue in 'on', 'off') {
    $options += '/resource:"' + $project + '\assets\Radio\switch-' + $cue + '.pcm",Radio.' + $cue
}
$chinesePack = Join-Path $project 'assets\Localization\zh-CN.json'
if (Test-Path -LiteralPath $chinesePack -PathType Leaf) {
    $options += '/resource:"' + $chinesePack + '",DarkwoodTogether.zh-CN.json'
} else {
    Write-Warning 'Chinese translation pack missing. This build will use English for all languages.'
}
# Stable source order preserves the module ID used by the multiplayer handshake.
foreach ($section in 'Gameplay', 'Integration', 'Framework') {
    [string[]]$sources = @(Get-ChildItem -LiteralPath "$project\src\$section" -File -Recurse -Filter '*.cs' |
        ForEach-Object FullName)
    if (!$sources.Count) { throw "Missing sources in $section" }
    [Array]::Sort($sources, [StringComparer]::Ordinal)
    $options += @($sources | ForEach-Object { '"' + $_ + '"' })
}
Invoke-Compiler 'Together' $options
$assembly = [Reflection.AssemblyName]::GetAssemblyName($plugin)
if ($assembly.Name -ne 'DarkwoodTogether') { throw 'Unexpected assembly name.' }
$version = $assembly.Version.ToString()
$release = $assembly.Version.ToString(3)
$files.Add('BepInEx/plugins/DarkwoodTogether.dll', $plugin)

# Keep a single copy of each notice and reconstruct the About text in release order.
$credits = Join-Path $build 'Credits'
$radio = $null
$lf = [string][char]10
$sections = foreach ($file in 'THIRD-PARTY-NOTICES.md', 'LICENSE', 'LICENSE.upstream',
    'licenses/BepInEx.txt', 'licenses/Harmony.txt', 'licenses/HarmonyX.txt',
    'licenses/HarmonyXInterop.txt', 'licenses/Mono.Cecil.txt', 'licenses/MonoMod.txt', 'licenses/UnityDoorstop.txt') {
    $text = [IO.File]::ReadAllText((Join-Path $project $file)).Replace([string][char]13, '')
    if ($file -eq 'THIRD-PARTY-NOTICES.md') {
        $text, $radio = $text -split '\n## Radio\n\n', 2
        if (!$radio) { throw 'Radio attribution is missing.' }
    }
    "--- $file ---" + $lf + $text.TrimEnd([char]10) + $lf
}
$about = ($sections -join $lf) + [Environment]::NewLine + [Environment]::NewLine + $radio.TrimEnd()
[IO.File]::WriteAllText($credits, $about, $utf8)
$payload = Join-Path $build 'Payload.zip'
$manifest = Join-Path $build 'Files.sha256'
$stream = [IO.File]::Create($payload)
try {
    $bundle = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        $rows = foreach ($row in $files.GetEnumerator()) {
            $entry = $bundle.CreateEntry($row.Key, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(2026, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $target = $entry.Open()
            try {
                $source = [IO.File]::OpenRead($row.Value)
                try { $source.CopyTo($target) } finally { $source.Dispose() }
            } finally { $target.Dispose() }
            (Read-Digest $row.Value) + '  ' + $row.Key
        }
    } finally { $bundle.Dispose() }
} finally { $stream.Dispose() }
[IO.File]::WriteAllLines($manifest, [string[]]$rows, $utf8)

$output = Join-Path $destination "Darkwood-Together-$release-Setup.exe"
$versionFile = Join-Path $build 'Release.cs'
$appFile = Join-Path $build 'app.manifest'
[IO.File]::WriteAllText($versionFile, ('[assembly: System.Reflection.AssemblyVersion("' + $version +
    '")][assembly: System.Reflection.AssemblyFileVersion("' + $version + '")]'), $utf8)
[IO.File]::WriteAllText($appFile, [IO.File]::ReadAllText("$setupDir\app.manifest").Replace('@@VERSION@@', $version), $utf8)
$options = @('/target:winexe', '/platform:x64', '/warnaserror+', ('/out:"' + $output + '"'),
    ('/win32manifest:"' + $appFile + '"'), ('"' + $versionFile + '"'), ('/resource:"' + $payload + '",Payload.zip'),
    ('/resource:"' + $manifest + '",Files.sha256'), ('/resource:"' + $credits + '",Credits'))
$options += @('mscorlib', 'System', 'System.Core', 'System.Drawing', 'System.Windows.Forms', 'System.IO.Compression', 'System.Xml' |
    ForEach-Object { '/reference:"' + $framework + '\' + $_ + '.dll"' })
$setupPack = Join-Path $project 'assets\Localization\Setup.zh-CN.tsv'
if (Test-Path -LiteralPath $setupPack -PathType Leaf) {
    $options += '/resource:"' + $setupPack + '",Setup.zh-CN.tsv'
} else {
    Write-Warning 'Setup translation pack missing. The installer will use English.'
}
$options += @('Installer.cs', 'Paths.cs', 'Program.cs', 'SetupText.cs' | ForEach-Object { '"' + (Join-Path $setupDir $_) + '"' })
Invoke-Compiler 'Setup' $options
foreach ($file in $plugin, $output) { Write-Output ("{0}  {1}" -f (Read-Digest $file), $file) }
