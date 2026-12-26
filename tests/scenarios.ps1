param(
    [string]$Mod = (Join-Path $PSScriptRoot '..\release\TrainingGround\TrainingGround.dll'),
    [string]$GameDir = 'D:\Steam\steamapps\common\Slay the Spire 2',
    [string]$Compiler = $env:STS2_CSC,
    [string]$Dotnet9 = 'dotnet',
    [string]$Things
)
$ErrorActionPreference='Stop'
$data = Join-Path $GameDir 'data_sts2_windows_x86_64'
$modPath = (Resolve-Path -LiteralPath $Mod).Path
$out = Join-Path ([IO.Path]::GetTempPath()) ('TrainingScenario-' + [Guid]::NewGuid().ToString('N') + '.dll')
$runtime = [IO.Path]::ChangeExtension($out, 'runtimeconfig.json')
$refs = @('System.Private.CoreLib','mscorlib','System.Runtime','System.Reflection','System.Collections','System.Console','System.Linq','System.Runtime.Loader','System.Threading.Tasks','System.Memory','0Harmony','GodotSharp','sts2','netstandard') |
    ForEach-Object { '-reference:' + (Join-Path $data "$_.dll") }
$roll = $env:DOTNET_ROLL_FORWARD
try {
    $env:DOTNET_ROLL_FORWARD = 'Major'
    $cases = 'ScenarioChecks.csx','ResourceFixtures.csx','CopyChecks.csx','EnchantChecks.csx','ResetChecks.csx',
        'DeckUndoChecks.csx','CounterToolsChecks.csx','MonsterToolsChecks.csx','SharingChecks.csx',
        'FormationChecks.csx','MonsterCatalogChecks.csx','MonsterShelfChecks.csx','OpeningChecks.csx','ResourceSourceChecks.csx',
        'TrainingResultChecks.csx' |
        ForEach-Object { Join-Path $PSScriptRoot $_ }
    dotnet $Compiler -noconfig -nostdlib -nologo -langversion:13 -target:exe -nullable:enable -utf8output "-out:$out" @refs @cases
    if ($LASTEXITCODE -ne 0) { throw 'Compilation failed' }
    # Match the game's CLR, which the bundled Harmony library targets.
    '{"runtimeOptions":{"tfm":"net9.0","framework":{"name":"Microsoft.NETCore.App","version":"9.0.7"}}}' | Set-Content -LiteralPath $runtime -Encoding ASCII
    $env:DOTNET_ROLL_FORWARD = 'LatestPatch'
    & $Dotnet9 exec --runtimeconfig $runtime $out $data $modPath
    if ($LASTEXITCODE -ne 0) { throw 'Scenario checks failed' }
    if ($Things) {
        $thingsPath = (Resolve-Path -LiteralPath $Things).Path
        # The model catalog is cached for the life of a process. Use a fresh
        # process to keep the modded formations independent of the vanilla run.
        & $Dotnet9 exec --runtimeconfig $runtime $out $data $modPath $thingsPath
        if ($LASTEXITCODE -ne 0) { throw 'THINGS formation checks failed' }
    }
} finally {
    $env:DOTNET_ROLL_FORWARD = $roll
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out }
    if (Test-Path -LiteralPath $runtime) { Remove-Item -LiteralPath $runtime }
}
