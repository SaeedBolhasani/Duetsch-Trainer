# Private learner configuration and upgrade

Do not put real Telegram IDs, names, bot tokens or private configuration in commits, issues, screenshots or build arguments. `.private/` and `.env` are excluded from Git and Docker build context. The private learner file is mounted read-only at runtime, never baked into the image.

## Configuration

Keep the current `TELEGRAM_ALLOWED_USER_IDS` value in the server's `.env`: those IDs default to German/English (`de-en`). Add other learners in `.private/learners.json`. Its object keys are Telegram numeric ID strings, with values containing `courseId` (`de-en` or `en-fa`) and optional `displayName` for greetings. For example, using a fictitious ID:

```json
{
  "123456789": { "courseId": "en-fa", "displayName": "نام نمایشی" }
}
```

Replace the fictitious entry with the intended learner's real values **on the server only**. Keys in this file are also authorized IDs; they do not need to be added to the legacy allowlist. Use `{}` to retain only legacy allowed German users. If a file path is explicitly configured but missing, startup fails instead of silently assigning a default language. Direct `dotnet` execution reads `.private/learners.json` relative to the working directory unless `TRAINER_LEARNERS_FILE` overrides it. Compose sets that variable to `/run/trainer-private/learners.json`.

Assignments are bound in SQLite when a learner is created. Existing users migrate to `de-en`. Changing an existing assignment in configuration fails startup; it does not switch languages or reset progress. Restore the original assignment. Keep disabled users' profile entries offline if removing authorization, so you can restore their original course later.

## Server upgrade (manual; not run by the coding agent)

1. Back up the current SQLite volume using `./scripts/backup.sh` and retain the current image/commit. Stop the bot before an offline database copy. Do not delete the Docker data volume.
2. Pull the verified commit with `git pull --ff-only`.
3. Create `.private/learners.json` privately and copy the prepared private configuration through an authenticated channel. Preserve the existing `.env` token and allowed IDs. Do not use the fictitious ID above.
4. Allow the container runtime user to read the directory and file. The bundled .NET Linux image uses UID 1654: on a normal Linux Docker host run `sudo chown -R 1654:1654 .private`, `sudo chmod 700 .private`, and `sudo chmod 600 .private/learners.json`. For remapped/rootless Docker, use the mapped runtime UID instead. Never make the file world-readable. `.env` stays owned by the operator with mode 600.
5. Run `./scripts/deploy.sh`. It builds and tests before replacing the container. `docker compose` mounts the private directory read-only and keeps SQLite in the existing `trainer-data` volume.
6. Check `docker compose logs --tail=100 trainer`. The additive transactional schema upgrade assigns legacy rows to `de-en`, preserves their primary keys and all scheduling/history/cache rows, and adds onboarding state. English content imports on each startup with stable IDs; unchanged reimports are safe.
7. Verify each learner's `/review`, `/progress`, `/settings`, `/sample`, import and export. The English learner must see English/Persian, never German cards. The legacy learner must retain German cards and progress. If Telegram has not previously allowed a private conversation, the English learner must open the bot and send `/start`. The personalized greeting and sample remain pending until Telegram accepts both. A delivery failure between greeting and sample may repeat the greeting on retry.

No live Telegram message is sent by the implementation/test process. Onboarding is sent only by the running bot after deployment or in response to a permitted incoming message. Tests use a fake Telegram HTTP transport.

Persian progress is a localized text summary with period selectors; the existing English chart renderer remains available for German users. Speech providers speak the course's target language. Both normal and slow audio cache keys include the voice identity; English and German pronunciations cannot collide.

For rollback, stop the upgraded bot and restore the saved database and previous image together. Do not run two pollers against the same bot or database. Course assignments and onboarding state are private runtime data.
