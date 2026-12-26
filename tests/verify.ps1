<#
  Offline metadata checks. Supply the SDK-free Roslyn compiler and Mono.Cecil
  from ILSpy via parameters or STS2_CSC and STS2_CECIL. Neither the game nor
  the mod is loaded into the CLR. The only output file is a temporary verifier.
#>
param(
    [string]$Mod = (Join-Path $PSScriptRoot '..\release\TrainingGround\TrainingGround.dll'),
    [string]$GameDir = 'D:\Steam\steamapps\common\Slay the Spire 2',
    [string]$Compiler = $env:STS2_CSC,
    [string]$Cecil = $env:STS2_CECIL,
    [string]$SkinChanger,
    [string]$BaseLib,
    [string]$RitsuLib
)
$ErrorActionPreference = 'Stop'
if (!$Compiler -or !$Cecil) { throw 'Specify -Compiler <csc.dll> and -Cecil <Mono.Cecil.dll>.' }
if (Test-Path -LiteralPath $Mod -PathType Container) { $Mod = Join-Path $Mod 'TrainingGround.dll' }
$Mod = (Resolve-Path -LiteralPath $Mod).Path
$manifest = (Resolve-Path -LiteralPath ([IO.Path]::ChangeExtension($Mod, 'json'))).Path
$Compiler = (Resolve-Path -LiteralPath $Compiler).Path
$Cecil = (Resolve-Path -LiteralPath $Cecil).Path
$config = (Resolve-Path -LiteralPath ([IO.Path]::ChangeExtension($Compiler, 'runtimeconfig.json'))).Path
$data = Join-Path $GameDir 'data_sts2_windows_x86_64'
$game = (Resolve-Path -LiteralPath (Join-Path $data 'sts2.dll')).Path
$refs = @('System.Private.CoreLib','System.Runtime','System.Console','System.Collections','System.Linq',
    'System.Memory','System.Text.Json','System.Runtime.Loader','netstandard','mscorlib') |
    ForEach-Object { '-reference:' + (Join-Path $data "$_.dll") }
$output = Join-Path ([IO.Path]::GetTempPath()) ("TrainingGroundVerify-" + [Guid]::NewGuid().ToString('N') + '.dll')
$oldRoll = $env:DOTNET_ROLL_FORWARD
try {
    $env:DOTNET_ROLL_FORWARD = 'Major'
    dotnet $Compiler -noconfig -nostdlib -nologo -target:exe -langversion:13 -nullable:enable -utf8output `
        "-out:$output" @refs "-reference:$Cecil" (Join-Path $PSScriptRoot 'Verify.csx')
    if ($LASTEXITCODE -ne 0) { throw 'Verifier compilation failed.' }
    $check = @($Cecil, $Mod, $manifest, $game)
    foreach ($path in @($SkinChanger,$BaseLib,$RitsuLib)) {
        if ($path) { $check += (Resolve-Path -LiteralPath $path).Path }
        else { $check += '-' }
    }
    dotnet exec --runtimeconfig $config $output @check
    if ($LASTEXITCODE -ne 0) { throw 'TrainingGround verification failed.' }
} finally {
    $env:DOTNET_ROLL_FORWARD = $oldRoll
    if (Test-Path -LiteralPath $output -PathType Leaf) { Remove-Item -LiteralPath $output }
}
