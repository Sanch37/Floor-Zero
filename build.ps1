param(
    [string]$GameDir = 'D:\Steam\steamapps\common\Slay the Spire 2',
    [string]$Compiler = $env:STS2_CSC,
    [string]$Output = (Join-Path $PSScriptRoot 'release\TrainingGround')
)
$ErrorActionPreference = 'Stop'
$manifest = Join-Path $PSScriptRoot 'TrainingGround.json'
$version = [version](Get-Content -LiteralPath $manifest -Encoding UTF8 -Raw | ConvertFrom-Json).version
$project = [xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot 'TrainingGround.csproj') -Raw)
if ($version.ToString(3) -ne $project.Project.PropertyGroup.Version) { throw 'Project and manifest versions must match' }
$gameData = Join-Path $GameDir 'data_sts2_windows_x86_64'
if (!(Test-Path -LiteralPath (Join-Path $gameData 'sts2.dll'))) { throw 'Game assemblies not found' }
New-Item -Path $Output -ItemType Directory -Force | Out-Null
if (!$Compiler) {
    dotnet build (Join-Path $PSScriptRoot 'TrainingGround.csproj') -c Release -o $Output "-p:GameDir=$GameDir"
} else {
    # SDK-free build with a local Roslyn toolset and the game's bundled .NET reference assemblies.
    $names = @('System.Private.CoreLib','System.Runtime','System.Collections','System.Linq','System.Threading.Tasks','System.Threading','System.Console','System.IO.Compression','System.Runtime.Extensions','System.Memory','System.Runtime.InteropServices','System.Reflection','System.ObjectModel','System.Collections.Concurrent','System.Text.RegularExpressions','System.Text.Json','System.Collections.Immutable','System.Linq.Expressions','System.Diagnostics.Process','System.ComponentModel.Primitives','System.ComponentModel','System.Text.Encoding.Extensions','System.Text.Encodings.Web','System.Threading.Thread','netstandard','mscorlib','0Harmony','GodotSharp','sts2')
    $refs = $names | ForEach-Object { $path = Join-Path $gameData "$_.dll"; if (Test-Path -LiteralPath $path) { "-reference:$path" } }
    $sources = Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' -Recurse -File | Where-Object { $_.FullName -notmatch '\\(bin|obj|release|tests)\\' } | Select-Object -ExpandProperty FullName
    # The standalone compiler does not generate the SDK's assembly attributes.
    $obj = New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot 'obj\standalone') -Force
    $stamp = Join-Path $obj.FullName 'Version.g.cs'
    @"
[assembly: System.Reflection.AssemblyVersion("$version.0")]
[assembly: System.Reflection.AssemblyFileVersion("$version.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("$version")]
"@ | Set-Content -LiteralPath $stamp -Encoding ASCII
    $sources += $stamp
    $prevRoll = $env:DOTNET_ROLL_FORWARD
    try {
        $env:DOTNET_ROLL_FORWARD = 'Major'
        dotnet $Compiler -noconfig -nostdlib -target:library -optimize+ -deterministic+ -langversion:13 -nullable:enable -utf8output -nologo "-out:$Output\TrainingGround.dll" @refs @sources
    } finally { $env:DOTNET_ROLL_FORWARD = $prevRoll }
}
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
Copy-Item -LiteralPath $manifest -Destination $Output
Write-Output "Built $Output"
