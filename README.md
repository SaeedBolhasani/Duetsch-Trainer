# Deutsch Trainer

Personal German sentence and vocabulary practice via Telegram. .NET 10, Telegram.Bot, EF Core SQLite, FSRS-6 and Azure neural speech. One polling worker, no inbound port or separate services. English meanings and instructions by default.

## First run on Ubuntu / Hassan's server

Prerequisites: Docker Engine + Compose v2, outbound HTTPS to Telegram and Azure Speech, enough disk for .NET container builds. No domain or TLS certificate is needed. Use a dedicated bot from [@BotFather](https://t.me/BotFather), not an existing bot with a webhook. Create a Speech resource in Azure, then get the key and resource region. The default voice is `de-DE-KatjaNeural`; change it if you prefer another German neural voice. Speech synthesis can incur charges. Only imported German text is sent to Azure, not recordings or translations.

Clone directly on the server (Git, Docker Engine and Compose v2 must already be installed):

```sh
git clone https://github.com/SaeedBolhasani/Duetsch-Trainer.git ~/deutsch-trainer
cd ~/deutsch-trainer
umask 077
cp .env.example .env
chmod 600 .env
nano .env
./scripts/deploy.sh
```

For future updates, run `git pull --ff-only` and `./scripts/deploy.sh` from `~/deutsch-trainer`.

Alternatively, upload from your local machine (Bash, WSL or Linux):

```sh
export DEPLOY_HOST=ubuntu@YOUR_SERVER
export DEPLOY_KEY=/path/to/AWS2.pem
./scripts/upload.sh
ssh -i "$DEPLOY_KEY" "$DEPLOY_HOST"
cd ~/deutsch-trainer
cp .env.example .env
chmod 600 .env
nano .env
./scripts/deploy.sh
```

Set the actual bot token, your numeric Telegram ID(s), Speech key/region and local reminder settings in `.env`. If you do not know your Telegram user ID, temporarily configure a dummy numeric allowed ID (e.g. 1), start the bot, privately send `/whoami`, then update the allowlist and rerun deployment. Do not commit or share `.env`. The bot will refuse study access from unlisted users, including all group chats. `/whoami` only exposes the sender's own ID. All allowlisted users may import into the shared content catalog; review histories remain separate.

```sh
docker compose logs -f trainer
# stop following logs with Ctrl+C (the container continues running)
./scripts/backup.sh
```

The first build runs tests before starting the container. Persistent data lives in a named Compose volume; never use `docker compose down -v` unless you intend to delete your learning history. Rebuild with the same deploy script after uploading new source. For a full recovery, stop the worker and restore the verified tar archive into the same data volume (after backing up its current contents). `backup.sh` stops/restarts the bot briefly, includes the SQLite files, and does not include credentials. Copy archives off the server. `/export` is an analytical export, not a full database restore.

## Local development

Install .NET 10 SDK. From root:

```sh
dotnet restore DeutschTrainer.slnx
dotnet test DeutschTrainer.slnx -c Release
dotnet build DeutschTrainer.slnx -c Release
```

Supply environment variables in your shell/IDE (the console app does not automatically read `.env`; Compose does). Start `dotnet run --project src/DeutschTrainer.Bot` from the repository root. Do not run two workers using the same bot token/database. SQLite initializes on the first run via EF `EnsureCreated`; this is an initial schema, not a migrations workflow. Before evolving the schema, introduce EF migrations or an explicit backed-up data migration. No automatic destructive reset is performed.

## Learning workflow

- `/start` or `/help`: commands; `/review`: start/resume, with due cards first.
- `/mode mixed|reading|listening|speaking`: rotate modes automatically or select one. Reading prompts German, listening prompts only audio, speaking prompts the English meaning. Speaking voice messages trigger reveal; compare your recording with the reference and self-rate. No speech recognition or pronunciation score. Ratings require reveal and are saved atomically with the next due date. Stale buttons cannot re-rate a completed review.
- `/stats`: introduced cards, due cards, today's reviews and new cards, Again count, streak. Introduced does not mean mastered.
- `/reminder 18:00` or `/reminder off`, `/timezone Europe/Berlin`: time-zone-aware reminders, at most one recorded successful reminder per local date. A process crash immediately after sending can cause a duplicate. After a restart, overdue reminders for the current local day can be sent. Changing zone does not rewrite historical local dates.
- `/import`: send a JSON file as a Telegram document (max 2 MB). `/export`: download your progress, reviewed-card content and full rating history as JSON.
- `/stop`: clears the current prompt without rating it. `/review` resumes selection.
- Defaults: 10 new sentences and 5 new vocabulary cards/day, due reviews unlimited. Mixed mode starts new cards in reading and cycles based on review count; one shared FSRS state per card (not one per exercise). No automatic daily lesson generation: ChatGPT produces curated JSON lessons and you import them. The included lesson is a newly authored sample of 10 introductions and 5 vocabulary cards, not a verbatim export of previous conversations.

## Lesson import contract

```json
{
  "schemaVersion": 1,
  "lessonId": "a1-day-02",
  "title": "Everyday German",
  "cards": [
    {
      "id": "a1-d02-s01",
      "kind": "sentence",
      "german": "Ich hätte gern einen Kaffee.",
      "meaning": "I would like a coffee.",
      "tip": "Use hätte gern to make a polite request.",
      "pattern": "Ich hätte gern + accusative object.",
      "examples": ["Ich hätte gern ein Wasser."]
    }
  ]
}
```

Use stable globally unique card IDs, `sentence` or `vocabulary` kinds, and nonempty German and meaning fields. Reimport updates tips/patterns/examples/order without resetting progress; changing the German, meaning, kind or owning lesson requires a new ID. Missing cards are not deleted. `title` is validated but not used in the bot UI. Import validates the full lesson before saving. `lessons/day-01.json` seeds an empty DB; further lessons should be sent via Telegram, not copied into the seed directory of an existing DB.

## Implementation notes

- `DeutschTrainer.Core`: entities, EF mapping, scheduler, import, study use cases and speech/cache interfaces.
- `DeutschTrainer.Bot`: composition root, environment configuration, sequential polling, private chat routing, Telegram audio adapter and reminders. Polling and reminders share a serialized loop, avoiding SQLite writer contention. Long-poll timeout is 20 seconds, and external calls can delay reminders. Polling acknowledges failed updates after logging their type; use `/review` to recover a persisted prompt. A Telegram send and DB write cannot be one transaction; after a crash, duplicate messages are possible, duplicate ratings are guarded.
- `DeutschTrainer.Tests`: unit tests and SQLite integration tests using the real EF provider with an in-memory database; fake speech/Telegram audio transport for deterministic cache tests. Tests do not require live credentials.
- FSRS-6: default 21 weights from the [published model](https://github.com/open-spaced-repetition/fsrs4anki/wiki/The-Algorithm), 90% target retention, simplified scheduling policy (10-minute Again, 30-minute first Hard, integer-day successful reviews, no optimizer/fuzz/Anki-specific learning state). Not an exact Anki scheduler port. FSRS memory states are stored, along with review log for future parameter optimization. This implementation has not been cross-validated against an upstream FSRS engine yet.
- Speech: Azure [REST API](https://learn.microsoft.com/en-us/azure/ai-services/speech-service/rest-text-to-speech) and SSML, normal 0%, slow -25%, 24 kHz MP3. Cache key includes bot ID, provider/voice/format/version, speed and text; store returned Telegram `file_id`, not `file_unique_id`. On invalid cached file ID, regenerate once. Network/rate-limit errors are not treated as invalid cache entries. Audio title and filename never contain the German answer.

## Acceptance checklist before daily use

1. Docker build passes on the target server. The local Release xUnit suite passed all 17 tests on 2026-11-28, and a Release publish build succeeded with .NET SDK 10.0.404.
2. Authorized and unauthorized users tested, group access denied.
3. Import sample twice, rate one card, restart container, verify `/stats` and persisted review; old rating button cannot double-count.
4. Try both audio speeds and ensure natural pronunciation; replay to exercise cached ID. Verify that a listening prompt does not expose the answer as a title.
5. Switch speaking mode and record a voice message; manually compare and rate.
6. Set a nearby reminder time; test `/reminder off`, timezone and restart.
7. Export and backup, then verify archive integrity and practice a restore on a separate test deployment.

Validated on 2026-11-28: all 17 Release tests passed, and the bot's Release publish build succeeded. Live Telegram/Azure behavior and Docker runtime operation have not been verified. No server deployment has been performed. The first deployment builds and tests before starting the service.
