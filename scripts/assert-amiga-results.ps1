param([Parameter(Mandatory)][string]$Report)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$document = [xml]::new()
$document.Load((Resolve-Path -LiteralPath $Report).Path)
$summary = $document.TestRun.ResultSummary
$counts = $summary.Counters
$results = $document.TestRun.Results.UnitTestResult
$total = [int]$counts.total
$passed = [int]$counts.passed
$failed = [int]$counts.failed
$skipped = [int]$counts.notExecuted
Write-Host "Amiga integration results: $total total, $passed passed, $failed failed, $skipped skipped."

# A filtered or incomplete run must not turn green. Allow new tests to increase the total.
if ($total -lt 21478 -or $summary.outcome -ne 'Completed' -or
    [int]$counts.executed -ne $total -or $passed -ne $total -or
    $failed -ne 0 -or $skipped -ne 0 -or
    @($results).Count -ne $total -or @($results.outcome -cne 'Passed').Count -ne 0) {
    throw 'Expected at least 21,478 Amiga tests, all executed and passed with zero failures and zero skips.'
}
