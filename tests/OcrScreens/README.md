# Windows screenshot OCR regressions

Sets B–Q contain 182 synthetic Windows screenshots labeled independently before their first runs on 2026-12-21. The labels and PNG hashes are fixed. These are now development regressions. They cannot estimate the probability of success on unseen screenshots.

* B (default, 12) covers files, tasks, chat, code and dialogs.
* C (8) adds smaller type, alternating backgrounds, selected rows, dense grids and code.
* D (6) uses native Windows Forms controls rendered offscreen at 96 DPI with synthetic data, including a dark event list and an order grid. The console and code examples use multiline text boxes. Keep leading indentation for D.

* E (12) includes multiple DPI settings, currency columns, logs, dialog messages, a report, and an editor with indentation. First run on 6c201e4 passed 4 of 12 complete screens.

* F (12) adds fractional spacing, adjacent debit and credit amounts, horizontal rules, and mixed fonts. First run on f27c7d8 passed 4 of 12 complete screens.

* G (12) includes mixed-font logs, an order grid, missing fields, chat spacing and code. First run on e495479 passed 3 of 12 complete screens.

* H (12) adds grid controls, currency, file lists and mixed-font dialogs. First run on d7507ba passed 2 of 12 complete screens. D04 and H06 expect combined button text, while C08 and G08 expect separate buttons. Keep scoring against the original labels.

* I (12) includes dense item numbers, folder paths, event IDs, terminal output and multi-currency amounts. First run on 0ebe566 passed 5 of 12 complete screens.

* J (12) includes file icons, selected rows, dialogs, terminal output, numbered lists and chat. First run on 6adfe21 passed 1 of 12 complete screens.

* K (12) includes 96–192 DPI grids with real icons, error messages, a progress window, shell output, a code editor and chat. First run on 9fdb16e passed 2 of 12 complete screens.

* L (12) includes dark telemetry, empty grade cells, chat timestamps, code indentation, settings, dialogs and punctuation. First run on 6555081 passed 3 of 12 complete screens.

* M (12) includes currency, selected services, temperature fields, a ticket list, chat, a code editor and dialogs. First run on 6f99e19 passed 4 of 12 complete screens.

* N (12) adds dense part lists, file transfers, paths, an interactive shell, settings, print controls and threaded messages. First run on 78d9a84 passed 4 of 12 complete screens.

* O (12) adds tightly spaced grids, mail fields, mixed graphics and captions, and indented code. First run on ca6c084 passed 5 of 12 complete screens.

* P (12) adds scrollbars, repeated file icons, aligned settings, console text and a code editor status bar. First run on e463831 passed 3 of 12 complete screens.

* Q (12) adds status icons, mixed-duration media, a dark log, tabs, forms and a threaded conversation. First run on 121132a passed 0 of 12 complete screens.

* R (12) adds synthetic desktop screens with mixed text, filenames, dark backgrounds, icons and sparse tables. First run on c6a4d91 passed 4 of 12 complete screens.
* S (12) is a separate synthetic holdout created after the first R run. Its 289 reference text entries and 214 table cells were frozen on 2026-12-29. First run on fa6a887 passed 6 of 12 complete screens.
* T (12) and U (12) cover multi-column screens, mixed file icons, code, prices, forms and alternating table rows. Both sets were drawn offline at 96, 120 or 144 DPI and frozen on 2026-12-29 before either run. T has 294 text regions including 214 cells and U has 293 regions including 215 cells. T passed 5/12 on 778e76b. U passed 3/12 on the source used for a1c3aa0. Subsequent runs on those sets measure regressions.
* V (12) adds UI scenes with new labels and combinations of controls. W (12) uses independently generated offscreen Windows controls. Both banks were frozen on 2026-12-29 and first scored together on a8cdb88. V passed 4/12, W passed 3/12. The combined 7/24 missed the 22/24 target. Both sets are now development regressions. Keep the original results separate from subsequent improvements.
* X (12) combines independent desktop scenes at 96–144 DPI with a downsampled, grainy printed tag. Its original 2026-12-29 run on 13d7e86 passed 0/12 at the same strict threshold. Examples include a dropped percentage in paired readouts, a close button interpreted as a letter, and a misread serial number. Retests on these images are development results.

* Y (12) was frozen independently on 2026-12-29. It covers 276 text regions including tables with 220 cells and eight blanks, code, chat, logs and controls. The first run on b3ca9b5 passed 5/12. The failures included a fraction, dropped text in a ticket grid, right-aligned values, code operators, a missing period, status symbols and Copy All joining controls. Later runs are regressions.

Run all 24 sets separately with different output folders. Set `$set` to each letter from B through Y. A new blind assessment needs new images and labels frozen before reviewing any OCR output.

Use PowerShell 7 and the signed migration checks with the release OCR bundle. Choose a new output directory outside the installation.

```powershell
$manifest = Join-Path $output 'screens.json'
New-Item -ItemType Directory -Path $output
./tests/OcrScreens/Compare-Screens.ps1 -Set $set -WriteManifest $manifest
& $signedChecks --ocr-fixtures $manifest --output (Join-Path $output 'results')
$report = Join-Path $output 'results/ocr-fixture-checks.json'
$score = ./tests/OcrScreens/Compare-Screens.ps1 -Set $set -Report $report
$score | Format-Table
if ($score.Count -ne @{B=12;C=8;D=6;E=12;F=12;G=12;H=12;I=12;J=12;K=12;L=12;M=12;N=12;O=12;P=12;Q=12;R=12;S=12;T=12;U=12;V=12;W=12;X=12;Y=12}[$set] -or ($score | Where-Object { !$_.Exact -or !$_.CopyAll -or !$_.Workflow })) {
    throw 'Screenshot acceptance incomplete'
}
```

The runner can return a nonzero exit code on an imperfect read. Keep the report and score the whole set. A missing screenshot counts as a failure. Exact requires every visible nonempty text region in order with the original punctuation, case and spacing, and every table cell at the original position including blanks. Decorative graphics are excluded. B and C omit leading code indentation. Only visible path characters are expected. Cell counts are diagnostic and never substitute for exact screens.

CopyAll checks the text returned by the copy command, allowing CRLF or LF. It is blank for older reports lacking that field. Workflow checks the runner's recognition, selection, editable conversion, alignment, undo and redo assertions. These checks do not exercise another application reading the system clipboard.

Count a complete screenshot only if Exact, CopyAll and Workflow are all true. Use a separate score for every new group of screenshots, with inputs, expected labels and build frozen before opening the results. Keep the original first-run score if a group is reused for development.

The regression labels are deliberately strict. For example, B05 expects a capital I where the font also renders a lowercase l identically. D04 expects the two action buttons on one line. C08 expects separate text regions for the three buttons. Keep discrepancies visible even if a human could understand the output.
