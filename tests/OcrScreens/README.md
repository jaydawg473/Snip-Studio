# Windows screenshot OCR regressions

These 12 synthetic Windows screenshots were labeled independently before their first run on 2026-12-21. The labels and PNG hashes are fixed. The cases include light and dark file lists, uneven columns, truncation, blank cells, repeated rows, icons, code, logs, chat, email and a dialog. They are now development regressions. They cannot estimate the probability of success on unseen screenshots.

Use PowerShell 7 and the signed migration checks with the release OCR bundle. Choose a new output directory outside the installation.

```powershell
$manifest = Join-Path $output 'screens.json'
New-Item -ItemType Directory -Path $output
./tests/OcrScreens/Compare-Screens.ps1 -WriteManifest $manifest
& $signedChecks --ocr-fixtures $manifest --output (Join-Path $output 'results')
$report = Join-Path $output 'results/ocr-fixture-checks.json'
$score = ./tests/OcrScreens/Compare-Screens.ps1 -Report $report
$score | Format-Table
if ($score.Count -ne 12 -or ($score | Where-Object { !$_.Exact -or !$_.CopyAll -or !$_.Workflow })) {
    throw 'Screenshot acceptance incomplete'
}
```

The runner can return a nonzero exit code on an imperfect read. Keep the report and score the whole set. A missing screenshot counts as a failure. Exact requires every visible nonempty text region in order with the original punctuation, case and spacing, and every table cell at the original position including blanks. Leading code indentation and decorative graphics are outside these labels. Only visible path characters are expected. Cell counts are diagnostic and never substitute for exact screens.

CopyAll checks the text returned by the copy command, allowing CRLF or LF. It is blank for older reports lacking that field. Workflow checks the runner's recognition, selection, editable conversion, alignment, undo and redo assertions. These checks do not exercise another application reading the system clipboard.
