# Snip Studio 0.7.2 release candidate

- Check for updates keeps the download action visible in the compact window. Snip Studio can save an installer directly after verifying its SHA-256 checksum and timestamped Automation Forge signature.
- If an existing file blocks the update download, Snip Studio identifies the file and offers to open its folder so you can move it and retry.
- PDF export responds to cancellation during image compression. An existing destination is preserved if the export is canceled.
- OCR checks split source rows in one local model load while retaining each row’s geometry and literal-text checks.
- OCR uses source pixels to distinguish straight and curly quotation marks when the surrounding text and punctuation give a unique match. Ambiguous marks keep the original recognition output.
- Cropping and PNG export preserve the source color of partially transparent pixels. Fully transparent pixels carry no hidden color in saved snips.
- A temporary lock on the settings file leaves the load retryable. When the file becomes available, Snip Studio can read the saved settings again.
- Setup recognizes the signed 0.7.1 installation and checks its files against the predecessor catalog before applying changes.
- During rollback, Setup validates backups before moving installed files and keeps recovery files when a backup or restore destination cannot be verified.

Release verification is recorded separately for the exact signed Windows package.
