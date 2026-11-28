#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077
mkdir -p backups
chmod 700 backups
archive="backups/trainer-$(date -u +%Y%m%dT%H%M%SZ).tar.gz"
# Stop the writer for a consistent SQLite backup, including WAL if present.
was_running=$(docker compose ps --status running -q trainer)
[[ -n "$was_running" ]] || { echo 'Trainer must be running before backup.'; exit 1; }
trap 'docker compose start trainer >/dev/null' EXIT
docker compose stop trainer >/dev/null
docker compose run --rm --no-deps -T --entrypoint tar trainer -C /data -czf - . > "$archive.tmp"
tar -tzf "$archive.tmp" >/dev/null
mv "$archive.tmp" "$archive"
echo "Backup: $archive"
