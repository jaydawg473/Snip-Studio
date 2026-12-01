# Snip Studio 0.7.2 release candidate

- Check for updates keeps the download action visible in the compact window. Snip Studio can save an installer directly after verifying its SHA-256 checksum and timestamped Automation Forge signature.
- PDF export responds to cancellation during image compression. An existing destination is preserved if the export is canceled.
- OCR checks split source rows in one local model load while retaining each row’s geometry and literal-text checks.
- Setup recognizes the signed 0.7.1 installation and checks its files against the predecessor catalog before applying changes.

Release verification is recorded separately for the exact signed Windows package.
