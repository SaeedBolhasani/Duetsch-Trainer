#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
command -v docker >/dev/null || { echo 'Install Docker Engine and the Compose v2 plugin first.'; exit 1; }
docker compose version >/dev/null
if [[ ! -f .env ]]; then
  umask 077; cp .env.example .env
  echo 'Created .env. Edit it with your Telegram token, user ID and Azure Speech settings, then rerun.'
  exit 1
fi
chmod 600 .env
if ! grep -Eq '^TELEGRAM_BOT_TOKEN=.+$' .env || ! grep -Eq '^TELEGRAM_ALLOWED_USER_IDS=.+$' .env; then
  echo 'Set TELEGRAM_BOT_TOKEN and TELEGRAM_ALLOWED_USER_IDS in .env.'; exit 1
fi
if [[ ! -f .private/learners.json ]]; then
  echo 'Create .private/learners.json using docs/learners.md before deploying (use {} for legacy German-only configuration).'; exit 1
fi
# Build executes tests before replacing the existing container.
docker compose build trainer
docker compose up -d --no-build trainer
docker compose ps
echo 'Check startup: docker compose logs --tail=100 trainer'
