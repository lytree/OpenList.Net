## Version
`{{VERSION}}` (sha `{{SHORT_SHA}}`)

{{RELEASE_NOTES}}

## Frontend
Built from this repository (`frontend/`, Vue 3 + TSX + Element Plus) as part of
this release — the bundle and the API it ships with always come from the same commit.

## Downloads
Headless server, self-contained builds for Linux (glibc / musl),
Windows and macOS (amd64 + arm64) — no .NET runtime required. Each bundle also
ships `cli/openlist`, an ops CLI for password recovery and storage admin; it
talks to the database directly and works when the server is not running
(`openlist admin random` resets a locked-out admin password).
Desktop control app (Server + GUI) bundles for Linux (glibc), Windows and macOS
(amd64 + arm64). A `.sha256` checksum accompanies each asset.

## Docker
```
docker pull ghcr.io/{{OWNER}}/openlist-net:{{VERSION}}
```
