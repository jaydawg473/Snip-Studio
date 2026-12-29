#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName='Score')]
param(
    [ValidateSet('B','C','D','E','F','G','H','I','J','K','L','M','N','O','P','Q','R','S','T','U','V','W','X','Y')][string]$Set = 'B',
    [Parameter(Mandatory,ParameterSetName='Prepare')][string]$WriteManifest,
    [Parameter(Mandatory,ParameterSetName='Score')][string]$Report
)
$ErrorActionPreference = 'Stop'
$root = if ($Set -eq 'B') { $PSScriptRoot } else { Join-Path $PSScriptRoot $Set }
$expected = @(Get-Content -LiteralPath "$root/expected.json" -Raw | ConvertFrom-Json)
if ($expected.Count -ne @{B=12;C=8;D=6;E=12;F=12;G=12;H=12;I=12;J=12;K=12;L=12;M=12;N=12;O=12;P=12;Q=12;R=12;S=12;T=12;U=12;V=12;W=12;X=12;Y=12}[$Set] -or
    ($expected.Name | Sort-Object -Unique).Count -ne $expected.Count) { throw 'Incomplete screenshot set' }
$fixtures = foreach ($test in $expected) {
    if ($test.Name -notmatch '^[0-9]{2}$') { throw 'Invalid fixture name' }
    $file = Join-Path $root ($test.Name + '.png')
    if ((Get-FileHash -LiteralPath $file).Hash -ne $test.SHA256) { throw "Changed fixture $file" }
    [ordered]@{Name=$test.Name; InputPath=$file; ExpectedLines=$test.ExpectedLines}
}
if ($WriteManifest) {
    if (Test-Path -LiteralPath $WriteManifest) { throw 'Choose an unused manifest path' }
    @{Fixtures=$fixtures} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $WriteManifest
    return
}

$data = (Get-Content -LiteralPath $Report -Raw | ConvertFrom-Json).Fixtures
function Test-SameStrings($actual,$wanted) {
    if ($actual.Count -ne $wanted.Count) { return $false }
    for ($i=0; $i -lt $wanted.Count; $i++) {
        if (![string]::Equals($actual[$i],$wanted[$i],[StringComparison]::Ordinal)) { return $false }
    }
    return $true
}
foreach ($test in $expected) {
    $found = @($data | Where-Object Name -CEQ $test.Name)
    $row = $found[0]
    $valid = $found.Count -eq 1 -and $row.InputSHA256 -eq $test.SHA256
    $lines = $valid -and (Test-SameStrings $row.ActualLines $test.ExpectedLines)
    $copyLines = $test.ExpectedLines
    $matched = 0
    $total = 0
    $table = $null
    if ($test.Table.Count) {
        $copyLines = @(foreach ($cells in $test.Table) {
            ($cells | Where-Object { $_.Length -gt 0 }) -join ' '
        })
        $trs = [regex]::Matches([string]$row.Table.Html,'<tr>(.*?)</tr>')
        $table = $valid -and $trs.Count -eq $test.Table.Count
        for ($i=0; $i -lt $test.Table.Count; $i++) {
            $cells = $test.Table[$i]
            $total += $cells.Count
            if ($i -ge $trs.Count) { continue }
            $tds = [regex]::Matches($trs[$i].Value,'<td [^>]*>(.*?)</td>')
            if ($tds.Count -ne $cells.Count) { $table = $false }
            for ($j=0; $valid -and $j -lt [Math]::Min($cells.Count,$tds.Count); $j++) {
                $value = [Net.WebUtility]::HtmlDecode($tds[$j].Groups[1].Value)
                if ([string]::Equals($cells[$j],$value,[StringComparison]::Ordinal)) { $matched++ }
            }
        }
        $table = $table -and $matched -eq $total
    }
    $copy = $null
    if ($null -ne $row.CopyAll) {
        $copy = $valid -and (Test-SameStrings ($row.CopyAll -split '\r?\n') $copyLines)
    }
    [pscustomobject]@{
        Case=$test.Name
        Exact=$lines -and ($null -eq $table -or $table)
        Lines=$lines
        Table=$table
        Cells="$matched/$total"
        CopyAll=$copy
        Workflow=$valid -and $row.Passed
        RecognitionMs=[int]$row.RecognitionMilliseconds
    }
}
