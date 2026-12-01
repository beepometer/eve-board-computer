param([Parameter(Mandatory)][string] $ResultsDirectory)

$ErrorActionPreference = 'Stop'
$required = @(
    'AmarrToDodixieAndItsDetourArePinnedInEveryPreference',
    'ManyNpcs_AreKnown',
    'JitaTradeHub_HasItsInGameName',
    'Statics_CsvMapsJSpaceSystemsToWormholeTypes',
    'JSpaceSystems_HaveClassEffectAndStatics'
)
$passed = foreach ($file in Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.trx' -Recurse) {
    [xml] $trx = Get-Content -LiteralPath $file.FullName -Raw
    $trx.TestRun.Results.UnitTestResult | Where-Object outcome -eq 'Passed' | ForEach-Object testName
}
foreach ($name in $required) {
    if (-not ($passed -match "\.$name(\(|$)")) {
        throw "Required real-data test missing or skipped ($name)"
    }
}
