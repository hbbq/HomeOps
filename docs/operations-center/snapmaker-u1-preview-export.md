# Snapmaker U1 print preview export

HomeOps retains the slicer preview when it observes a completed Snapmaker U1 run with a matching thumbnail already acquired by the normal printer poll. Filename and size checks tie the preview to the live run. A completion first learned from history has no verified thumbnail identity and does not backfill an image. This keeps polling and history imports independent of preview availability.

The export keeps up to eight completed previews for 30 days in the local HomeOps operations data directory. Expired entries are hidden from both routes and pruned on the next successful preview write. A PNG is limited to 512 KiB and 1024 pixels per dimension. The export accepts static PNGs and retains their exact bytes.

Trusted local processes can call `GET http://127.0.0.1:54110/api/operations/snapmaker-u1/previews/v1` with `X-BQ-Preview: 1`. The response contains an `items` array with opaque `id`, raw `sha256`, UTC `finishedAt`, `width` and `height`. Append the ID to that route to read the corresponding PNG, using the same header. Both endpoints require direct loopback requests and reject browser origin and fetch headers. They expose no job names or paths. Disabling the Snapmaker integration disables this export. The export is read-only and makes no requests to the printer.

BQ Intelligence independently applies artifact eligibility, disclosure and image preparation rules. Export access grants access to local preview bytes only.
