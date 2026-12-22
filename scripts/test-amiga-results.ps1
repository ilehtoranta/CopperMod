# Exercise the TRX gate on hosted CI without any Kickstart images.
$ErrorActionPreference = 'Stop'
$report = Join-Path ([IO.Path]::GetTempPath()) "amiga-$([guid]::NewGuid()).trx"

function Test-AmigaReport {
    param([int]$Passed, [int]$Failed = 0, [int]$Skipped = 0, [switch]$ExpectSuccess)
    $executed = $Passed + $Failed
    $total = $executed + $Skipped
    $results = '<UnitTestResult outcome="Passed"/>' * $Passed +
        '<UnitTestResult outcome="Failed"/>' * $Failed +
        '<UnitTestResult outcome="NotExecuted"/>' * $Skipped
    @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>$results</Results>
  <ResultSummary outcome="Completed">
    <Counters total="$total" executed="$executed" passed="$Passed" failed="$Failed" notExecuted="$Skipped"/>
  </ResultSummary>
</TestRun>
"@ | Set-Content -LiteralPath $report

    try {
        & "$PSScriptRoot/assert-amiga-results.ps1" -Report $report
    } catch {
        if ($ExpectSuccess -or $_.Exception.Message -notlike 'Expected at least*') { throw }
        return
    }
    if (!$ExpectSuccess) { throw 'Incorrectly accepted an incomplete or non-passing test run.' }
}

try {
    Test-AmigaReport -Passed 21478 -ExpectSuccess
    Test-AmigaReport -Passed 21479 -ExpectSuccess
    Test-AmigaReport -Passed 21478 -Skipped 1
    Test-AmigaReport -Passed 21478 -Failed 1
    Test-AmigaReport -Passed 21477
} finally {
    if (Test-Path -LiteralPath $report) { Remove-Item -LiteralPath $report }
}
