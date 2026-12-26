<#
  Offline checks for the existing TrainingGround.dll. Only the test harness
  is compiled. Pass the three optional mod DLLs, including RitsuLib's runtime
  variant for the current game version, not its loader or settings assembly.
#>
param(
    [string]$Mod = (Join-Path $PSScriptRoot '..\release\TrainingGround\TrainingGround.dll'),
    [string]$GameDir = 'D:\Steam\steamapps\common\Slay the Spire 2',
    [string]$Compiler = $env:STS2_CSC,
    [string]$Dotnet9 = 'dotnet',
    [string]$SkinChanger,
    [string]$BaseLib,
    [string]$RitsuRuntime
)
$ErrorActionPreference = 'Stop'
if (!$Compiler -or !$SkinChanger -or !$BaseLib -or !$RitsuRuntime) {
    throw 'Specify -Compiler <csc.dll>, -SkinChanger <DLL>, -BaseLib <DLL> and -RitsuRuntime <runtime DLL>.'
}
$data = (Resolve-Path -LiteralPath (Join-Path $GameDir 'data_sts2_windows_x86_64')).Path
$compilerPath = (Resolve-Path -LiteralPath $Compiler).Path
$assemblies = @($Mod, $SkinChanger, $BaseLib, $RitsuRuntime) | ForEach-Object {
    if (!(Test-Path -LiteralPath $_ -PathType Leaf)) { throw "DLL not found: $_" }
    (Resolve-Path -LiteralPath $_).Path
}
$refs = @('System.Private.CoreLib','System.Runtime','System.Linq','System.Collections','mscorlib',
    'netstandard','System.Console','System.Memory','System.Runtime.Loader') |
    ForEach-Object { '-reference:' + (Join-Path $data "$_.dll") }
$out = Join-Path ([IO.Path]::GetTempPath()) ('TrainingDiagnostics-' + [Guid]::NewGuid().ToString('N') + '.dll')
$runtime = [IO.Path]::ChangeExtension($out, 'runtimeconfig.json')
$roll = $env:DOTNET_ROLL_FORWARD
try {
    $env:DOTNET_ROLL_FORWARD = 'Major'
    dotnet $compilerPath -noconfig -nostdlib -nologo -target:exe -langversion:13 -nullable:enable -utf8output `
        "-out:$out" @refs (Join-Path $PSScriptRoot 'DiagnosticsChecks.csx')
    if ($LASTEXITCODE -ne 0) { throw 'Diagnostics test compilation failed.' }
    '{"runtimeOptions":{"tfm":"net9.0","framework":{"name":"Microsoft.NETCore.App","version":"9.0.7"}}}' |
        Set-Content -LiteralPath $runtime -Encoding ASCII
    $env:DOTNET_ROLL_FORWARD = 'LatestPatch'
    & $Dotnet9 exec --runtimeconfig $runtime $out $data @assemblies
    if ($LASTEXITCODE -ne 0) { throw 'Diagnostics checks failed.' }
} finally {
    $env:DOTNET_ROLL_FORWARD = $roll
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out }
    if (Test-Path -LiteralPath $runtime) { Remove-Item -LiteralPath $runtime }
}
