#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
: "${DEPLOY_HOST:?Set DEPLOY_HOST to ubuntu@YOUR_SERVER}"
: "${DEPLOY_KEY:?Set DEPLOY_KEY to the local SSH private key path}"
# Use a fixed remote path; never upload credentials, private keys or SQLite data.
ssh -i "$DEPLOY_KEY" "$DEPLOY_HOST" 'mkdir -p "$HOME/deutsch-trainer"'
tar --exclude='./.env' --exclude='./.git' --exclude='./data' --exclude='./backups' --exclude='*/bin' --exclude='*/obj' --exclude='*.pem' -czf - . |
  ssh -i "$DEPLOY_KEY" "$DEPLOY_HOST" 'tar -xzf - -C "$HOME/deutsch-trainer"'
echo 'Uploaded source. SSH into the server, configure .env, and run scripts/deploy.sh.'
