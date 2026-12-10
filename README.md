# Deutsch Trainer

Personal German sentence and vocabulary practice via Telegram. .NET 10, Telegram.Bot, EF Core SQLite, FSRS-6 and German neural speech via Edge TTS. One polling worker, no inbound port or separate services. English meanings and instructions by default.

## Menu and progress dashboard

The legacy six-button reply keyboard is removed explicitly for registered, allowlisted learners on startup and whenever /start, /menu or Back opens the menu. The native Telegram slash-command menu is registered on every startup; type / or open Telegram’s Menu button. Inline flashcard and settings controls remain available. Daily reminders no longer recreate the reply keyboard. Back returns from Learning type to Settings (or the main menu), and from Settings, Progress or the review card to the main menu without discarding the active card. /stats or /progress opens the seven-day dashboard; use its buttons or /stats 30 to switch to 30 days.

The dashboard shows daily new and repeat reviews, self-rated recall distribution, introduced sentence/vocabulary coverage, and the next seven local calendar days of scheduled reviews (excluding overdue cards, which are reported separately). Mode counts and recall rate refer to the selected period; deck coverage, streak, due now and total reviews are current/all-time. Recall counts Hard, Good and Easy as recalled and is not a proficiency or speech-accuracy score. Zero-history days are included.

Charts are PNG images generated locally using Python Pillow and DejaVu fonts installed by Docker; no learning history is sent to an external chart service. If rendering is unavailable, the bot displays the same statistics as text. No database migration is needed.

## Immediate retry queue

Again returns a card after two other rated cards; Hard after five. A ready retry takes precedence over due or new cards. If the ordinary queue runs out, pending cards return immediately until all are rated Good or Easy. No additional daily new-card allowance is consumed. The queue persists in SQLite across pauses, restarts and mode changes.

The first rating updates FSRS and review statistics as usual; immediate retries do not create additional FSRS reviews or boost stability. After a successful retry, the original conservative interval starts from the successful recall; an Again retry caps that interval at the next local calendar day. Due cards are available from local midnight, never at a particular hour. Immediate retries remain available during the current session; completed cards cannot become due again the same calendar day. Legacy timestamps are interpreted by their local calendar date, with at least one date boundary after the last review. Dashboard and reminders show pending retries separately from due reviews. Progress export includes the queue.

Additive SQLite tables for retries and playback preferences are created automatically at startup. No manual migration is needed.

## Rich study cards

Reading and listening cards carry German audio inside the same Telegram message as the prompt and inline controls. Revealing adds the translation, grammar tip, pattern, examples and four FSRS ratings; choose Normal or Slow in Settings; the saved learner-wide speed is used for every displayed card, with separate cached Telegram file IDs. Learning type uses a single-choice radio-style selector; the selected mode applies to subsequent cards. Speaking prompts hide the German audio until reveal so they remain genuine recall exercises. Long answers that exceed the Telegram audio-caption limit offer a Full notes button; use Back to card to return to the audio card.

Rating immediately advances to the next card without separate confirmation messages. The bot edits the active Telegram message whenever possible and sends a replacement while retiring the previous message when switching between text and media. A persistent active-message record protects against old callbacks and survives restarts. Telegram can refuse deletion of older messages; in that case the bot attempts to remove their keyboard, and stale tokens are still rejected.

Existing databases receive an additive PromptMessages table automatically at startup; no learning-progress reset or manual migration is needed. Old v0.1 messages that are not tracked by the new bot may remain in chat history.

## First run on Ubuntu / Hassan's server

Prerequisites: Docker Engine + Compose v2, outbound HTTPS/WebSocket access to Telegram and Microsoft Edge's speech service, enough disk for .NET container builds. No domain or TLS certificate is needed. Use a dedicated bot from [@BotFather](https://t.me/BotFather), not an existing bot with a webhook. Speech defaults to `edge-tts` with `de-DE-KatjaNeural`: no account, login or API key is needed. It uses an unofficial online integration, so service changes may require updating the pinned package. Only German text is sent for synthesis, not recordings or translations.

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

Set the actual bot token, your numeric Telegram ID(s) and local reminder settings in `.env`. No voice credentials are required. Existing `.env` files automatically use Edge unless `TRAINER_SPEECH_PROVIDER=azure` is explicitly set; old Azure keys are ignored in Edge mode. To use Azure instead, set `TRAINER_SPEECH_PROVIDER=azure`, `AZURE_SPEECH_KEY`, `AZURE_SPEECH_REGION` and optionally `AZURE_SPEECH_VOICE`. If you do not know your Telegram user ID, temporarily configure a dummy numeric allowed ID (e.g. 1), start the bot, privately send `/whoami`, then update the allowlist and rerun deployment. Do not commit or share `.env`. The bot will refuse study access from unlisted users, including all group chats. `/whoami` only exposes the sender's own ID. All allowlisted users may import into the shared content catalog; review histories remain separate.

```sh
docker compose logs -f trainer
# stop following logs with Ctrl+C (the container continues running)
./scripts/backup.sh
```

The first build runs tests before starting the container. Persistent data lives in a named Compose volume; never use `docker compose down -v` unless you intend to delete your learning history. Rebuild with the same deploy script after uploading new source. For a full recovery, stop the worker and restore the verified tar archive into the same data volume (after backing up its current contents). `backup.sh` stops/restarts the bot briefly, includes the SQLite files, and does not include credentials. Copy archives off the server. `/export` is an analytical export, not a full database restore.

## Local development

Install .NET 10 SDK. For local Edge audio, also install Python and `pip install edge-tts==7.3.1` with the `edge-tts` command on PATH (Docker includes this). From root:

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
- FSRS-6: default 21 weights from the [published model](https://github.com/open-spaced-repetition/fsrs4anki/wiki/The-Algorithm), 90% target retention, simplified scheduling policy (calendar-day intervals, Again due the following day after immediate relearning, no optimizer/fuzz/Anki-specific learning state). Not an exact Anki scheduler port. FSRS memory states are stored, along with review log for future parameter optimization. This implementation has not been cross-validated against an upstream FSRS engine yet.
- Speech: [edge-tts](https://github.com/rany2/edge-tts) 7.3.1 runs as a subprocess without a shell, normal 0%, slow -25%, 24 kHz MP3, with a 45-second timeout. Docker installs its isolated Python environment. Azure remains optional through the existing provider. Cache key includes bot ID, provider/voice/format/version, speed and text; store returned Telegram `file_id`, not `file_unique_id`. Switching providers generates separate cache entries. If a cached ID fails during a media edit, retry sending a fresh message with the same ID before treating the ID as invalid. A separate persistent SQLite MP3 cache is keyed by provider/voice/format/version, speed and text, independently of the bot ID. Newly synthesized MP3s are saved before upload. On invalid Telegram IDs or a changed bot, re-upload the cached MP3 rather than synthesizing again. Older file-ID-only cache entries remain usable; an old clip whose ID is no longer valid may need one new synthesis. The new table is created on startup. Both caches live in the existing SQLite data volume and are preserved by restarts and backups. Logs distinguish Telegram file-ID hits, local MP3 hits and synthesis misses without logging card text or credentials. Network/rate-limit errors are not treated as invalid cache entries. Audio title and filename never contain the German answer.

## Acceptance checklist before daily use

1. Docker build passes on the target server. The local Release xUnit suite passed all 18 tests on 2026-11-28, and a Release publish build succeeded with .NET SDK 10.0.404.
2. Authorized and unauthorized users tested, group access denied.
3. Import sample twice, rate one card, restart container, verify `/stats` and persisted review; old rating button cannot double-count.
4. Change audio speed under Settings, return with Back and resume review. Ensure natural pronunciation; replay to exercise cached ID. Verify that a listening prompt does not expose the answer as a title.
5. Select Speaking via Learning type, check that only one choice is marked, and record a voice message in a subsequent card; manually compare and rate.
6. Set a nearby reminder time; test `/reminder off`, timezone and restart.
7. Export and backup, then verify archive integrity and practice a restore on a separate test deployment.

Validated on 2026-11-28: all 18 Release tests passed, and the bot's Release publish build succeeded. The C# Edge provider generated normal and slow German MP3s against the live service without credentials. Live Telegram delivery still needs a check on your server. The deployment builds and tests before starting the service.


## Fixed learner courses

Each Telegram ID has a single server-configured course: `de-en` (German/English) or `en-fa` (English/Persian). Existing allowed IDs, cards, FSRS history, retry queues and audio caches remain German/English. There is no language-switching menu. See [private configuration and deployment steps](docs/learners.md) before upgrading.

The English/Persian seed has **504 original curated words**, not the textbook *504 Absolutely Essential Words*. It is imported idempotently even when German content already exists. Persian learners receive Persian controls, progress summaries, onboarding and English pronunciation (`en-US-JennyNeural`). German speech and existing cache identities remain compatible.

`/sample` sends a course-specific schema-v2 template and ChatGPT instructions; it is also sent during first onboarding. Download [English/Persian sample JSON](samples/sample-en-fa.json), [German/English sample JSON](samples/sample-de-en.json), and [Persian ChatGPT instructions](samples/chatgpt-fa.md). Schema v1 German files remain accepted for German learners only. Schema v2 uses `targetText` and explicit `courseId`; the internal `German` database column is retained for migration compatibility.

New Telegram uploads are private to the importing learner; bundled seed content is shared only within its course. External lesson/card IDs are namespaced internally by course and owner. Exports contain only the requesting learner's visible course content, reviews, retries and progress. Identity-changing reimports require new card IDs.


Use `/again`, or tap **Review again** after completing the queue, to repeat cards reviewed on your current local date as many times as desired. This practice survives restarts, stays within your learner/course, and does not change FSRS schedules or inflate review statistics. Again/Hard cards remain in the practice queue until recalled.
