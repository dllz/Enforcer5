# Enforcer — Telegram group management bot

Single .NET 10 console app. Redis is the main datastore; PostgreSQL is being rolled in one domain at a time, and global bans, the automatic checks' settings, warn counts, the tempban schedule, the role lists (`Helpers/Roles`), each group's config (settings, welcome, texts, extras, warn removal reasons; `Helpers/GroupConfigs`) and the mute lists (`Helpers/MuteStore`) already live only there (`docs/postgres-rollout.md`). New data goes to PostgreSQL; Redis is a cache and a communication system, not a store (Daniel, 2026-10-27). Deployed on Linux under systemd,
alongside blackwolf, and managed by **blackwolf's DeployBot** (see below).

## Build

```bash
export PATH="/Users/daniel.lotz/.dotnet:$PATH" && dotnet build Enforcer5.slnx -c Release
```

Build configs: `Debug`, `Release` (→ normal bot), `Premium` (→ premium bot).
Note the solution is `.slnx` (the SDK 10 format), not `.sln`.

Two bots are produced from one codebase via `DefineConstants` + per-config `AssemblyName`,
mirroring blackwolf:

| Config | Constant | Assembly | Token key | Image tag |
|---|---|---|---|---|
| `Release` | `NORMAL` | `Enforcer.dll` | `EnforcerAPI` | `enforcer-normal` |
| `Premium` | `PREMIUM` | `Enforcer Premium.dll` | `EnforcerPremiumAPI` | `enforcer-premium` |

`Debug` defines `NORMAL` too. Anything guarded by `#if PREMIUM` only exists in the premium
build — check both configs compile before finishing work.

---

## Code Style

We want code to always be maintainable, testable and an improvement on the code quality we
found. Refactoring to improve as we make changes.

This codebase predates that standard in places: static-everything, ~330 blocking `.Result`
calls, and broad `catch` blocks. That structure was deliberately **kept** during the .NET 10
migration to keep the diff reviewable, matching blackwolf. Improve it incrementally where
you are already working; don't start a global rewrite.

---

## Project Map

| Path | Purpose |
|---|---|
| `src/Enforcer5/Program.cs` | Entry point. Applies staged updates, starts Redis, then background threads |
| `src/Enforcer5/Helpers/Utilities.cs` | `Bot` (Telegram client, send helpers, config-backed paths) and `Redis` |
| `src/Enforcer5/Helpers/RegHelper.cs` | Config gateway — env vars win over `appsettings.json` |
| `src/Enforcer5/Helpers/LogHelper.cs` | Rotating file log (10MB + one `.old`) written to the tmpfs `LogPath` |
| `src/Enforcer5/Helpers/Updater.cs` | Staged-update support for DeployBot |
| `src/Enforcer5/Helpers/MessageExtensions.cs` | Bridges 13.x shapes 22.x dropped (`NewChatMember`, `IsServiceMessage`) |
| `src/Enforcer5/Handlers/UpdateHandler.cs` | Update routing, command dispatch |
| `src/Enforcer5/Helpers/TelegramGateway.cs`, `FloodControl.cs` | Every Telegram call: pacing under Telegram's limits and 429 handling, per lane (see Rate limits) |
| `src/Enforcer5/Helpers/TelegramErrors.cs` | What a failed Telegram call means (no send rights, no media rights, no admin rights, chat gone, migrated, message gone, topic closed, query too old, not a supergroup, target is an admin, member gone, or Other): the one place Telegram's error texts are matched |
| `src/Enforcer5/Helpers/BotRights.cs`, `MutedGroups.cs`, `GroupMigration.cs` | The bot's own standing per group (Daniel, 2026-11-06). `BotRights`: removed, muted (2 min, then tried again), admin, may delete, moved; from my_chat_member, the admin list and every refusal the gateway sees, and the gateway then answers posts to such a group itself (`KnownRefusalException`) without a call. Rules (`MutedGroups`, `UpdateHandler`): muted but admin, it says nothing and still acts; muted and not admin, it looks again after a minute, tells the owner and admins who can promote (`botLeavingMuted`) and leaves; not admin but may post, **extra-only**: nothing moderated or detected, members' commands, extras and welcomes work, an admin command is answered `botNotAdmin` at most every 3 hours (as is any action refused for rights). Removed from a linked admin chat: unlinked. `GroupMigration`: a basic group upgraded to a supergroup moves to its new id (PostgreSQL group row, tempbans, log channel and admin chat references, Redis `chat:{id}:…` keys). A reply whose message is gone goes out without it (the gateway sets allow_sending_without_reply, and tries once more without the reply if Telegram still refuses) |
| `src/Enforcer5/Handlers/AdminChatCommands.cs`, `Helpers/AdminChatRun.cs` | A group's commands typed in its admin chat (Daniel, 2026-12-27) run on the group: the update says it was typed there, and while the run is on, replies to the command and edits of what was sent go to the admin chat (`TelegramGateway` and `Bot.SendReply` ask `AdminChatRun`). Only for the group's own admins, never an anonymous one of the admin chat. A member must be named (id, @username, mention): replies are ignored. `Confirmed` ones (ban, tempban, kick, mute, tempmute, warn, prewarn, resetSettings) show Run and Cancel first, kept in Redis for 10 minutes. 🤫 beside Run does it silently: only the admin chat and the log channel are told (anything sent to the group during a silent run goes to the admin chat), also what its buttons do later. What was done to a member is answered with `Bot.SendNotice`, which also posts it in the group: use it for any new action command. `GroupOnly` ones are about a message or for members; a new command runs on the group unless it is put in `Own` or `GroupOnly` |
| `src/Enforcer5/Helpers/Clock.cs` | Time for the new code; simulated in the harness |
| `src/Enforcer5/Enforcement/` | The enforcement queue: every ban, kick, mute, unban, delete and permission change |
| `src/Enforcer5/Actions/` | The action seam (`docs/action-seam.md`): `ActionSeam.Run(ActionRequest)` is the one way to act on a member, with where it came from (`ActionSource`). Steps A to G done: bans, tempbans, unbans, kicks, mutes, tempmutes and unmutes from `Methods.*` and `Commands.Tempban`, `ActionEffects` owns the tempban schedule, the ban list and the ban record, `WarnActions` every warn, prewarn, media strike and warn removal (a warn at the limit asks for its own ban or kick), channel bans, deletes an admin asks for (/delmsg, /d, a report's Delete; a decision about the author), and raid mode's actions on members (`ActionSeam.SubmitAsync`, queued without waiting); `ActionLog` writes each action's log channel line once it went through (an admin's command as typed, once per command; the bot's own line from `ActionRequest.Log`), so callers no longer log actions themselves; `ActionHooks` runs registered `IActionHook`s before (block or change, only on admins' commands, buttons, reports and escalations, never the creator's or devs') and after (everything but the defences), within budgets, a failing hook counting as allow (none registered yet); `/batch` (`BatchPlan`, `Batches`) runs one command on a list of up to 5000 members after a preview any admin confirms, one member at a time through the seam, from PostgreSQL `batches`/`batch_items` (one running per group, resumed after a restart), with Stop, a summary and one log line; its decisions are labelled `batch`. Nothing outside `Actions/` and `Enforcement/` builds a job that acts on a member (`ActionSeamTests` checks); routine deletes and raid mode's lock stay direct; scripting (`docs/scripting-design.md`) builds on it |
| `src/Enforcer5/Actions/MemberNotices.cs`, `TempbanList.cs` | People told in private about their bans, tempbans and kicks, and when a ban ended (Daniel, 2026-12-28), called from `ActionSeam.Finish`; on for every group (`ConfigFlag.MemberNotices`, `/menu`). Nothing for raids, global bans, /batch, /kickme, silent runs and bans made in the Telegram app; no admin is named, a reason only from a typed command. Queue per edition in Redis (`membernotices:{edition}`), which is also how a notice goes to the other bot, once, when this one cannot write to the person; dropped after an hour. Tempbans show in one pinned list per person for every group of both bots (`membernotices:list:{user}` says which bot holds it), built from PostgreSQL, with `tg-time` tags the app counts down itself, so it is edited only when a tempban starts or ends; lost Redis: found again through getChat's pinned message. `/mytempbans` sends a fresh one |
| `src/Enforcer5/Commands/GroupCommands/ElevationPrompt.cs`, `Helpers/TelegramAdmins.cs` | `/elevate` by the creator, an `/auth` user, or a global admin or dev (who may also elevate themselves) asks first (Daniel, 2026-12-28): Enforcer only, or an admin in Telegram too (offered when the bot may add admins and they are a plain member), with the bot's own rights except adding admins and being anonymous. `/deelevate` takes the Telegram admin away where Telegram lets the bot edit it. A plain admin's half-hour elevation is not asked about and stays in the bot |
| `src/Enforcer5/Helpers/CommandLimiter.cs`, `CommandGate.cs` | Command, button and @admin limits and the slow lane |
| `src/Enforcer5/Raids/` | Raid detection, raid mode and raid telemetry; `Helpers/RaidCapture`, `MemberEvents`, `MemberTrust` feed it |
| `src/Enforcer5/Data/` | Repository interfaces, their Redis and PostgreSQL implementations, and `Repositories` (the composition root) |
| `src/Enforcer5/Detection/` | Detection v2 (`docs/detection-design.md`). **Pilot (Daniel, 2026-11-02): `DetectionPilot` limits it to groups Daniel (125311351) is a member of** (getChatMember, believed 6 h, changed at once by member updates; `DetectionEverywhere=true` ends it) and those a dev gave it for good (`/allowdetection <group id>`, which also puts it live with the NSFW and Like removed posts checks on; `/disallowdetection`, `/detectiongroups`; `group_entitlements` `detection`; 2026-12-28): elsewhere the new signs are not looked for, nothing is scored, recorded or reported and trust learning skips the group, while the old checks, the filters (with their trials, reports and bio/channel rules), `/banmedia` and BotGuard work everywhere. So far: each group's settings of the automatic checks as one `DetectionPolicy`, from PostgreSQL through `DetectionSettings` (memory, Redis cache), imported once from the old hashes by `LegacySettings`; the filters (`Filters`, `FilterCheck`: presets such as Arabic, RTL, invite links and phone numbers, and admins' own regex rules from `/filter`, which replace the old Arabic/RTL checks); the engine (`DetectionEngine`: signs from `SignCatalog`, scores, observe mode, `detections`), which every existing check in `OnMessage` (and the raid link report and premium mass add) tells what it did through `DetectionEngine.Checked`; the newcomer signs (`MessageSigns`: links, mentions, forwards, the same post as other newcomers; `NameSigns`: names copying an admin or a bot of the group, or claiming to be staff; `ProfileSigns`: bios, personal channels and the channels members point at, looked up through `Profiles`, a paced queue sharing `Helpers/LookupPacer` with the mention lookups); `SimilarityTuning`, every similarity threshold in one place, with `NearMisses` (comparisons just under one, for tuning with `tools/tuning/`); `MemberData` (new members' features and the channels and websites they point at), `Reputation` and `DetectionData` (channel and website reputation, implicit labels and each group's retention, nightly); `BannedMedia`, files banned in a group (an admin banning, not kicking, someone replying to it, from a report, or /banmedia; the bot's own ban over a file, lifted by an admin's unban), deleted when posted again; `DetectionReports`, which tells the admins (in private, or in a linked admin chat) about a member, one report a day with Ban, Mute, Warn, Prewarn (said in the group as the commands are), False report (`fine`: forgiven and exempt for 30 days, and what the bot did to them on its own taken back, `FalseReportUndo`: its ban, mute and warns, unless an admin acted since; a raid's Ignore does the same for raid mode's bans and mutes; Daniel, 2026-11-26) and Handled by bot (`handled`: a bad label, nothing done; Daniel, 2026-11-06), and Show messages (the text of every message the report is about, from `detections.message_text`, `FlaggedText`; Daniel, 2026-11-06), and `FilterTrials`, which asks them what to do when a rule's trial ends; `TrustLearning`, which raises the established level and moves the report level from the admins' decisions and tells them each time (with Undo), and `SignLearning`, which steps a sign down a level a night where its reports are mostly marked false (5 since its last change, under 30% confirmed; Daniel, 2026-11-26); `AllowedContent`, the files and texts a False report allowed for the content signs in a group (`allowed_content`; a file fine for NSFW in two groups is fine everywhere), and `TrustOverrides`, members set back to new with /untrust; and `Decisions`, which records every decision about a member (bot, admin command or button, Telegram app) as a label in `member_labels`, the data Detection learns a group's rules from; `AdminChats`, the chats linked as a group's admin chat, where the bot enforces nothing (no moderation, joins, Detection, raids or counting), answers /start and extras (its own, then the group's), and runs the group's commands on the group (`Handlers/AdminChatCommands`), and the premium edition stays for a premium group's admin chat |
| `src/Enforcer5/Detection/GroupNorms.cs` | What is normal in a group (Daniel, 2027-01-02), **only recorded, nothing acts on it**: how many ordinary new members show each sign, and a new member's score without the common ones, in `detections.evidence` (`norm`). The bar for going live, set beforehand, and the query that checks it are in `tools/tuning/norms.sql` |
| `src/Enforcer5/Detection/NormalChat.cs` | What ordinary talk in a group looks like, for `similar_to_banned` (Daniel, 2027-01-02), **only recorded**: vectors of a sample of established members' messages (`message_embeddings`, purpose `normal`, at most 2,000 a group), and with each match whether it would still be reported. `tools/tuning/normal-chat.sql` |
| `src/Enforcer5/Detection/EditCheck.cs`, `EditAudience.cs`, `EditWatch.cs` | The edit rules (Daniel, 2026-11-30; `EditCheck.Decide`): swapped-in media is NSFW-scanned whatever the group's NSFW setting (flagged or unscannable: deleted and reported; a new member's swap too); an established member's clean swap in a post more than 15 messages up (`EditAudience`, in memory) is reported (deleted if the group asks), in a recent post watched 10 minutes (`EditWatch`, a service; resumed after a restart from `detections` evidence `watch`): seen by 2 trusted members and not reported, only scored, else `edit_unseen` asks the admins. Late text edits count only when they add a link or mention (the `edittext` record keeps `hash|targets`); rewording is scored. A member's /report or @admin on a flagged edit: `edit_reported`, deleted for safety (Edits menu toggle, on by default). Data: 30 days to 2026-11-30, 26 edit reports marked false, none confirmed |
| `src/Enforcer5/Detection/Images/`, `Detection/NsfwSigns.cs` | NSFW images (Daniel, 2026-11-05): two ONNX models on the CPU (`NsfwModels`: ViT `AdamCodd/vit-base-nsfw-detector` decides, NudeNet 320n names the exposed parts as the reason), one queue scoring each `file_unique_id` once (`ImageScans`, `media_scores`). Signs `image_nsfw` (photos, stickers, image files, GIF and video previews from anyone: delete and report, Show sends the file) and `profile_nsfw` (a new member's every profile photo and their personal channel's latest posts on join and first post: mute and report by default, `profile_scans`); both off until a group turns them on (Detection menu, 🔞 NSFW images, shown only where the models are loaded). GIFs, videos, round videos, video stickers and image or video files are read as frames (`MediaDecoder`, `MediaFiles`: 8 spread over the whole and up to 4 at cuts with ffmpeg, 12 spread over an animated GIF or WebP with Skia; the worst frame counts), their preview first; a file is recognised by its first bytes when its name and type say nothing, a zip or PDF never downloaded; over 20 MB or without ffmpeg, the preview alone (Daniel, 2026-11-06). Stories cannot be read by bots. `/nsfwscan` (devs) runs the profile look over a group's members labelled bad and others for the evals. A publish keeps only the linux-x64 native libraries |
| `src/Enforcer5/Detection/EmojiCheck.cs`, `CustomEmojis.cs`, `NsfwEmojiSets.cs`, `EmojiSetBlocks.cs` | Custom emoji (Daniel, 2026-11-09): NSFW images posted as custom emoji (a message of only emoji shows them as a grid of pictures). A message carries only emoji ids; `CustomEmojis` looks each up once for every group and both editions (getCustomEmojiStickers, paced; memory and PostgreSQL `custom_emoji`, never the per-bot file id). `EmojiCheck`: an emoji from a pack banned in the group is deleted (`emoji_set`); where `image_nsfw` is on, an emoji from a pack known NSFW anywhere (`NsfwEmojiSets`, `nsfw_emoji_sets`) is deleted and reported and the pack banned in that group (`group_filters` target `emoji_set`, kind `auto`), else up to 20 of its emoji are scored like stickers and a flagged one marks its pack for every group. False report allows the pack in that group only (kind `allowed`); a dev's `/nsfwemoji <pack> clear` clears it everywhere. Nothing is looked up where no emoji pack is banned and the check is off |
| `src/Enforcer5/Detection/Ml/`, `Detection/SimilarToBanned.cs` | Step 15 (Daniel, 2026-11-05): `similar_to_banned`, a new member's message or image close to one that got someone removed, by vectors from the model service (Infinity: Harrier 270m for text, CLIP ViT-B/32 for images). Only in the pilot's groups; each group's mode for texts and images (/menu → Detection → 🧠; watching by default, live by default once `MlLive=true`; Daniel, 2026-12-09). Never stickers, which all look alike to CLIP; images from 0.9 (Daniel, 2026-12-29). The report links to the removed message, and after a False report **Ignore source** stops comparing with it (`allowed_content`, sign `similar_source`). A live match reports on its own and deletes nothing. References: the message a removal replied to, or for a removal decided on a report, the messages its detections were about by a sign about the text (`SignCatalog.AboutTheText`). At the first load after a start, removed messages whose text is kept in `detections.message_text` but have no vector are embedded once. Vectors in `message_embeddings`/`media_vectors` (pgvector `halfvec`); never the text or the image. Design section 13, step 15 |
| `src/Enforcer5/Joins/` | The join captcha (Daniel, 2026-12-22; `/menu` → Join captcha, off by default; `group_settings.join_captcha_*`, `Data/JoinCaptchaConfig`). `JoinRequests` takes `chat_join_request` updates: globally banned declined; in raid mode left for the admins; trusted here, established in another group (`group_stats`' level, not banned or set back to new there) or enough Werewolf games (`WerewolfStats`, blackwolf_api) approved; everyone else gets a captcha (`CaptchaTypes`: button, sum, emoji, image, rules quiz with a hidden word or the admins' own questions, random) in private, open for 12 hours (the log channel says after 5 minutes that nobody answered; Daniel, 2026-12-30), 2 tries. Open captchas are in Redis (`joincaptcha:{edition}:{chat}:{user}`), taken out on each answer so two presses at once count once. When anything fails the request stays with Telegram for the admins. A join the bot approved itself (`JoinEvent.ApprovedByBot`) is not vetted: raid detection counts it, unlike one an admin approved. A request through a link has `invite_link.creates_join_request`, not `via_join_request` (that is only for one without a link): `MemberEvents` reads both. `JoinSetup` shows on the menu whether the group is set up (the bot's invite right, Approve New Members, the saved link, links that let people straight in), with a guide, a link check and a button that makes a link that asks. `JoinLog` (2026-12-27) writes one log channel line per request once it is decided, with the reason (`joinLog*` strings), and the welcome ends with the same line, or `joinLetInEarly` (Redis `joinoutcome:{chat}:{user}`; 2026-12-30); captchas nobody answered are found by a loop over the Redis hash `joincaptcha:{edition}:waiting`, also after a restart. The Bot API tells nothing about another admin's link and its t.me page reads the same either way, so what a link does is known from the joins seen through it (`group_joins`, matched on the start of the link); the page only says whether it is dead |
| `src/Enforcer5/Commands/GroupCommands/UserHistory.cs`, `Data/PostgresMemberHistoryRepository.cs` | `/history`, also History under `/user` (Daniel, 2026-12-22): a member's joins of that group (`group_joins`, 180 days; one seen both as a message and a member update counts once), when they last left, and their names and usernames (`telegram_account_profiles`), sent to the admin in private. Someone never seen in the group shows nothing: their names were seen elsewhere |
| `src/Enforcer5/Accounts/` | Accounts that are one person in a group (Daniel, 2026-12-27), for someone who comes back after their account was deleted. `/joinaccounts` (a reply plus an id or @username, or two of them; also in the admin chat, for the group's own admins) shows a preview, `/unjoinaccounts` undoes it. A join adds the old account's warns to the new one's and counts its messages and time for trust (`MemberTrust.ValuesAsync`); roles and exemptions are never carried over. Per group in `group_account_links`, read into memory by `AccountLinks`; `user_identity_links` would join them in every group, roles included, so it is not used for this. `AccountSuggestions` asks the admins on a join (Detection's pilot groups, where reports go): same username (strong), same name of a deleted account (likely), or a long name only one gone or silent member held for a week (possible, `Judge`); nothing joins by itself, each pair is asked about once. Telegram gives a deleted account an empty name |
| `src/Enforcer5/Helpers/ReportStatus.cs` | The private copies of a /report or @admin kept up to date by editing them (Daniel, 2026-12-31), so the other admins see who is on it, which question waits for an answer (or got one), and what was done. The reply chain starts at the report, the bot's "Reported!" and admins' replies to the reported message; Telegram names only a reply's direct parent, so each reply to a known message joins it. An admin's reply with a question mark is a question; its asker gets one private message when the reply comes, since edits notify nobody. "3 min ago" is a `tg-time` tag the app counts itself. Edits: 1 s after someone takes it, acts or solves it, else at most every 30 s per report, all reports together 5 a second, held back in a raid. Followed for 48 hours, in memory and Redis (`reportstatus:{edition}`, with the short quotes); not Detection's own reports |
| `src/Enforcer5/Recovery/` | Data recovered after a data loss, offered to each group's admins before anything is written (`RecoveryOffers`): a dev imports a `RecoveryFile` with `/recovery` (held), previews and releases it; admins untick what they do not want and apply the rest, or none; values changed since are left alone (warns get the difference). PostgreSQL `recovery_offers`/`recovery_items` |
| `src/Enforcer5/Storage/` | PostgreSQL: connection, EF Core schema model and migrations, startup migration runner |
| `src/Enforcer5/Commands/` | Commands, callbacks, inline queries, menus. `/block`, `/unblock`, `/blocked` (`BlockCommands.cs`, `Models/BlockTarget.cs`) are the one blocklist command since 2026-11-09: a reply offers its sticker pack, emoji packs, inline bot and file (buttons when several), an argument names a pack, link, `@bot` or `/regex/`; they replaced /blocksticker, /blockinline, /banmedia and their un- and list commands |
| `src/Enforcer5/Attributes/` | `[Command]`, `[Callback]`, `[Query]` — bound by reflection at startup |
| `src/Enforcer5/Languages/` | XML localisation, copied to output |
| `deploy/` | `setup.sh`, `enf.sh`, systemd unit templates |
| `tests/Enforcer5.Tests/` | MSTest + Moq unit tests; run by the Docker build (see Testing) |

### Command dispatch

Who may run something in a group is `Methods.MayManage`: its admins, and global admins and devs everywhere (Daniel,
2026-12-28; the menu, `GroupAdminOnly` buttons, `/d`). `IsGroupAdmin` is for whom the checks leave alone.

`Bot.Initialize()` reflects over `Commands`, `CallBacks` and `Queries` looking for
`[Command]` / `[Callback]` / `[Query]` attributes and binds delegates. **This blocks
trimming and NativeAOT** — `PublishTrimmed` is off deliberately. A new command is just a
new attributed static method; nothing needs registering.

Several commands in one reply (`/ban spam /d`; Daniel, 2026-12-28): `Models/CommandChain` splits them and each runs as a
message of its own. Only `/s`, `/d` and `/delmsg` can be added to a ban, kick, mute or warn, straight after it or at the
end, so a reason never acts on anyone; saving runs first, deleting last. Not in admin chats.

The command menus Telegram shows are set by the bot at startup (`Helpers/CommandMenus.cs`, as in
blackwolf), not in BotFather, which they overwrite. A command in a public menu needs a short
`cmd{trigger}` description in `English.xml` (a test checks); staff commands take the attribute's
`Description`; `Menu = CommandMenu.…` places the exceptions (hidden, private only, admins).

---

## Configuration

All config comes from `RegHelper`. Keys are PascalCase and identical as JSON keys and env
vars, so a systemd `Environment=EnforcerAPI=...` line and an `appsettings.json` entry are
interchangeable.

**Env vars take precedence over `appsettings.json`.** This is a deliberate divergence from
blackwolf, where JSON wins and a stray file can silently override the unit file.

Copy `appsettings.template.json` → `appsettings.json` for local dev (gitignored).
Production ships no JSON file; everything comes from the systemd unit.

| Key | Notes |
|---|---|
| `EnforcerAPI` / `EnforcerPremiumAPI` | Bot token; which one is read is a compile-time choice |
| `TelegramServerUrl` | Optional self-hosted Bot API server |
| `TelegramFileUrl` | Optional. Where files sent to the bot are downloaded from, as `{TelegramFileUrl}/{token}/{file_path}`. Unset with a self-hosted server, it defaults to that server's host on port 80 plus `/file` (e.g. `http://192.168.0.51/file`); our Bot API server answers 404 on its own `/file/bot{token}/` route, and blackwolf uses the same port-80 address. Unset without a server, the official API is used |
| `RedisConnection` / `RedisPassword` | Shared instance with blackwolf; DB index 0 |
| `PostgresConnection` | Optional. One database shared by both editions; empty turns every PostgreSQL feature off. See `docs/postgres-rollout.md` |
| `NsfwModelPath` | Optional. Folder with `vit-nsfw-int8.onnx` and `nudenet-320n.onnx` (not in the repo or image); empty or a file missing turns the NSFW check off. `NsfwThreads` (default 2), `NsfwThreshold` (0.9, the ViT score that flags) and `NsfwPartThreshold` (0.5, NudeNet's score at which a part is named as the reason; it never flags) tune it. Each edition that has it loads the models (about 300 MB of memory) |
| `FfmpegPath` | Optional. The ffmpeg binary the NSFW check reads videos, animated PNGs and HEIC/AVIF/TIFF with; empty looks for `ffmpeg` on the PATH (`deploy/setup.sh` installs it). Not found: GIFs, videos and video files are judged by their preview alone, as before 2026-11-06. The startup log (`app.log`) says which one was found |
| `MlServiceUrl` / `MlServiceKey` | Optional. The model service (Infinity on Apollo) for text vectors (`Detection/Ml`, `SimilarToBanned`); empty turns it off. `MlImageServiceUrl` (and `MlImageServiceKey`, default `MlServiceKey`) is the server for image vectors, another container (text on Apollo's CPU one, 7998; images on the GPU one, 7997); empty turns images off. The "Bot Started" notice says what is on. `MlTextModel`, `MlTextPrefix`, `MlImageModel` name the models; `MlLive=true` offers groups the Live mode once the eval passed. Never commit the key |
| `WerewolfApiKey` | Optional. Our key for the Werewolf API (blackwerewolf.com/developers; its account must have played in the last 6 months, or the key stops working), for the join captcha's games limits. Empty: games are not known and everyone not trusted already gets the captcha. `WerewolfApiUrl` defaults to `https://api.blackwerewolf.com`. Never commit the key |
| `PaymentProviderToken` | Telegram Payments. Never commit this |
| `ErrorChatId` | Errors and startup notices; falls back to `Constants.Devs[0]` |
| `LanguagesPath` | Live XML directory. Both production editions use `/opt/enforcer/Languages` |
| `TempLanguageFilesPath` | Per-edition upload staging; relative paths resolve against the app dir |
| `LogPath` | Per-edition rotating logs; relative paths resolve against the app dir |
| `DisplayTimeZone` | Display formatting only, default `Europe/Amsterdam` |

---

## Time handling

Split these two and do not conflate them:

- **Logic** (tempban expiry, `untilDate` sent to Telegram) — always pure UTC.
- **Display** — `Methods.DisplayNow()`, backed by `DisplayTimeZone`.

The pre-migration code used `DateTime.UtcNow.AddHours(2)` on both the write and read side
of tempbans. Those cancelled out, so the internal bookkeeping was fine; the bug was that
the same value went to Telegram's `untilDate`, which Telegram reads as UTC. Before
"fixing" any remaining offset, check whether a matching one exists on the other side.

---

## Telegram.Bot 22.x

Migrated from a private 13.x fork (`Telegram.Bot.Enforcer`). Things that bite:

- Long polling is `IUpdateHandler` + `ReceiverOptions`, **not** the `bot.OnMessage +=`
  event API — the offset is persisted in Redis (`bot:last_update` /
  `bot:last_Premium_update`) so restarts neither reprocess nor skip, and the simple event
  API gives no control over the starting offset.
- Methods dropped the `Async` suffix; several renamed (`SendTextMessage`→`SendMessage`,
  `KickChatMember`→`BanChatMember`, `GetFile`→`GetInfoAndDownloadFile`).
- Mutating calls return non-generic `Task` and **throw** instead of returning `false`.
- `replyToMessageId:` → `replyParameters:`, `disableWebPagePreview:` → `linkPreviewOptions:`.
- `Message.NewChatMember` (singular) and `MessageType.ServiceMessage` are gone —
  `MessageExtensions` provides both back as C# 14 extension members.
- Error handling uses typed `ApiRequestException` (`ErrorCode`, `Parameters.RetryAfter`).
  Blocking calls wrap it in `AggregateException`, so use `Bot.AsApiError(e)` to unwrap. What an
  error means is `TelegramErrors.Classify(e)`: never match Telegram's error text anywhere else.
- A Telegram call nobody awaits ends in `.Forget()` (`Helpers/TaskExtensions`), so its failure is
  reported with the update's chat instead of as an "Unobserved task exception".
- A post made as a channel has `SenderChat` = the channel and `From` = Telegram's shared
  placeholder `136817688`; the member behind it is never visible to bots. Act on the channel
  (`BanChatSenderChat`), never on `From`. Anonymous admins have `SenderChat` = the group itself.
  See `Models/ChannelPosts.cs`.
- Messages from other bots (Bot-to-Bot Communication Mode) never run commands, except from trusted
  bots (`Helpers/BotSenderFilter.cs`: Esme, GroupAnonymousBot, Channel_Bot). Esme may run
  `/uploadlanguage` without being in `langAdmins`; nothing else. `/cmd@bot` is matched without case.
  In groups `Detection/BotGuard.cs` judges every other bot's message: our own and the group's admin
  bots are ignored; a guest bot (Bot API 10.0: mentioned by a member, it answers without joining,
  `GuestBotCallerUser`) or a bot added by a non-admin is removed and banned, its caller or adder
  reported; the rest are checked like a member's message, flood aside. `getChatAdministrators`
  leaves other bots out, so a bot's admin status comes from `GroupBots` (getChatMember). Bots trusted
  in every group (`global_bots` via the dev's `/globaltrustbot`, or added/trusted by an admin of a
  premium group) are ignored everywhere like our own; a group's own `/untrustbot` still wins there,
  and the dev's `/globaluntrustbot` beats every trust.
  An admin who uses a bot the group has not trusted (posts through an inline bot, or calls a guest bot) gets a
  reply asking whether to trust it here, Trust or Not now, at most once a week per group and bot
  (`Detection/BotTrustPrompt.cs`, `bot_events` kind `asked`; Daniel, 2026-11-30).

---

## Rate limits, enforcement and raids

A raid can get a group deleted, so enforcement must never fail and Telegram must never be given a
reason to refuse it. Four pieces, outermost first:

- **`TelegramGateway`** wraps `Bot.Api`, so every call (the ~250 direct ones too) goes through
  `FloodControl`. Lanes: *messages* (send/edit/forward/copy) are paced to 3 per 3s per chat, 20 a
  minute per group and 25 a second bot-wide, below Telegram's 30, so moderation always has room; a
  message whose slot is more than 10s away, or whose chat is paused longer than that, fails at once
  with a 429 (`LocalRateLimitException`). *Moderation* (ban, restrict, delete, permissions) has its
  own 25 a second and never waits behind a pause: after a 429 it fails at once and the queue retries
  it. *Answers* to buttons and inline queries wait at most 3s. A 429 pauses that lane in that chat
  for its `retry_after`. Never `Thread.Sleep` a 429 again: that held enforcement permits for a minute.
- **`Announcements`**: a plain group message that hits a 429 goes out merged with the others once the
  pause is over. Messages with buttons and private ones are dropped.
- **`EnforcementQueue`**: every enforcement action is a job, journaled in Redis
  (`enforcement:{edition}:jobs`) before the caller hears back, retried after a 429, carried out
  after a restart. Chats take turns; within one, locks first, then bans and kicks, mutes, deletes,
  unbans, but a person's jobs keep their order. Callers use `Methods.BanUser`/`KickUser`/... as
  before; they wait up to 3s and treat "queued" as done. Telegram's "is an admin" is believed for 10
  minutes and "no rights" makes the chat probed once a minute (jobs wait 10 minutes for the rights).
  At least once: a job Telegram took just before a crash can run again after it; all are idempotent.
- **`CommandGate`/`CommandLimiter`**: commands, buttons and @admin reports per user and per group,
  with the slow lane (`slowlane:{user}` in Redis) instead of a ban. Real enforcement refunds the
  command's cost, so admins banning raiders are never slowed.
- **`RaidGuard`** (`Raids/`): signs per group from untrusted members only (`MemberTrust`: admins,
  the `auth`/`watch` lists and established members never count; nor do global admins, devs and anyone
  elevated, whom raid mode never mutes or bans either, `IsStaffAsync`, 2026-12-28; the `raid` buttons also
  work for global admins and devs), raid mode per `RaidMode` (human by
  default, auto, off; `/raid`, `/raidmode`), state in Redis (`raid:{edition}:{chat}`). Only harm
  (the same link, file or long text, floods, bare links) closes a group or touches people in auto
  mode; a surge of joins or the same plain text only holds new joiners back. Buttons carry their
  incident (`raid:{chat}:{action}:{incident}`). A restart forgets the last minute of signs; spam
  posted then that had not yet added up to a sign is not seen again (the chaos run allows for it).
  What admins do and what to check when one goes wrong: `docs/raid-runbook.md`.

- **Caches that keep a raid from costing a call per raider**: `AdminDirectory` (each group's admins,
  60 s, kept current from promotions and demotions in member updates; `chat:{g}:adminses:{u}` only
  means elevated), `ChatDetails` (getChat, 10 min), `MentionResolver` (where an @mention points, one
  lookup queue), `GroupSettings` (a busy group's settings hashes, 10 s), the queue's own record of
  who it muted, and quiet mode (`RaidGuard.Quiet`: no per-member notices or welcome, the log channel
  as a digest) while a raid alert or raid mode is on.

The cross-process seam (`IFloodSignal`) is a no-op; see `docs/postgres-rollout.md`.

## Redis

StackExchange.Redis 2.x. The connection is established lazily in `Redis.Start()` —
**never move it back into a static field initializer**, which is what made the old build
throw `TypeInitializationException` on Linux before anything could be logged.

The instance is shared with blackwolf. Enforcer uses DB index 0 (`Constants.EnforcerDb`).
`Redis.SaveRedis()` issues a BGSAVE and needs `AllowAdmin`.

Message objects stashed in Redis (`messageObject{i}` in `FlagCommands`) were serialised by
the 13.x types. The read path tolerates failures so pre-migration entries degrade rather
than throw — keep that.

### Repositories

We are working towards a Postgres migration. **New** data access goes behind a repository
interface in `Data/` (e.g. `IInlineBotBlockRepository`), with the Redis implementation
next to it and wiring in `Data/Repositories`. Callers never touch `Redis.db` for that
data. Commands are reflection-bound statics, so `Repositories` is a static composition
root rather than constructor injection. The existing direct `Redis.db` calls move over
when that code is touched.

The PostgreSQL migration goes **one domain at a time**, with Redis kept running; progress and
setup are in `docs/postgres-rollout.md`. The approved schema lives on `feature/postgres-migration`
(`docs/storage-erd.md`); copy tables from it unchanged rather than redesigning them. Do not port
that branch wholesale: it was one large migration, which is what the staged rollout replaces.

---

## Deployment

Docker is **artifact transport, not runtime**. CI builds `enforcer-normal` and
`enforcer-premium`, pushes to `registry.kayotech.nl`, and notifies the deploy chat
with deploy buttons (the DeployBot's `BuildDeploy.cs` handles the taps; they do what `/upgradeenforcer` does).
blackwolf's DeployBot then extracts the image to disk and restarts the systemd unit.
Nothing runs in a container in production.

Server layout:

```
/opt/enforcer/
├── Languages/                       # shared live XML used by both editions
├── normal/
│   ├── App/                          # Enforcer.dll + bundled Languages/ payload
│   │   ├── Update/                   # staging, picked up by Updater.ApplyPendingUpdate()
│   │   └── Backup/                   # source for /rollbackenforcer
│   ├── TempLanguageFiles/            # edition-specific upload staging
│   └── Logs/                         # tmpfs, 50MB, RAM-backed
└── premium/
    ├── App/                          # Enforcer Premium.dll + bundled Languages/ payload
    │   ├── Update/
    │   └── Backup/
    ├── TempLanguageFiles/            # edition-specific upload staging
    └── Logs/                         # tmpfs, 50MB, RAM-backed
```

At startup each edition seeds XML files missing from the shared live directory from its
bundled payload. Existing shared files are authoritative and are never overwritten by a
restart or deployment. Both processes monitor the shared directory and atomically replace
their in-memory language snapshot when XML files change. Admin upload staging remains
separate, while an accepted upload is atomically published to the shared directory.

Because deployments never update the live XML, the repo's `English.xml` and the live one can
drift apart. They had until October 2026: the live file had keys and text edits that git did
not. Treat the repo file as the source: change text there, then upload that file with
`/uploadlanguage`. Never upload an older repo copy over the live file without comparing them.

### Language uploads (`LanguageUpload/`)

Ported from blackwolf (`Werewolf Control/LanguageUpload/`, 2026-10). `/uploadlanguage` replying to an `.xml`
or a `.zip` of them (Esme sends it in the translators group) posts **one** message; a language admin
(`langAdmins`) or dev taps Review and decides in an **ephemeral** menu only they see (a normal message in
private). The chat message is then edited into the result ("Uploaded 7 of 12"). A plain `/uploadlanguage`
in the translators group is answered by premium only.

| File | What it does |
|---|---|
| `BatchIntake.cs` | Upload → files. Zip: top-level `.xml` only, plain names, count/size limits counted on what unpacks |
| `LanguageValidator.cs` | The checks, also used by /validatelanguages: language node and base length, clashes (fatal); placeholders, a key twice, GIF text over 200 (warnings); missing strings (info) |
| `BatchBuilder.cs` | Checks each file against English, the live files and the other files of the upload |
| `LanguageBatch.cs` | State: **Fatal** never uploads, **Warning** grouped by kind + key (accepting lets it through in every file), **Info** never blocks |
| `BatchStore.cs` | `{TempLanguageFilesPath}/batches/<id>/`, one change at a time per batch, 24h |
| `BatchMenu.cs` / `BatchReport.cs` / `IssueText.cs` | Pure rendering; callback data `lb:<id>:<op>:<n>` |
| `LanguagePublisher.cs` | `.enforcer-languages.lock` beside the live folder (both editions), re-check, temp file + rename |
| `LanguageUploads.cs` | Telegram glue: download, post, callbacks, ephemeral send/edit |

DeployBot commands (run in blackwolf's deploy chat): `/enforcerstatus`,
`/upgradeenforcer`, `/forceenforcer`, `/rollbackenforcer`, `/startenforcer`,
`/stopenforcer`. They share blackwolf's `OpLock`, so werewolf and enforcer deploys cannot
interleave. Bootstrap an empty installation with `/forceenforcer normal` and
`/forceenforcer premium`; `/upgradeenforcer` requires an existing process to apply the
staged files. Binary rollback does not roll back the persistent shared language directory.

Server-side: `enf status`, `enf restart <config|all>`, `enf logs <config> [service|app]`.

### Logging

1. `Console.Error.WriteLine` → journald (`journalctl -u enforcer-normal -f`)
2. `LogHelper.AppendLog` → rotating files under `LogPath`: `error.log` (`LogHelper.Error`) and `app.log` (`LogHelper.Info`, at
   most 50 lines a second; the background queues log each item there: images, profile lookups). Both 10MB + one `.old`.
   Times are UTC.
3. `LogPath` is a **50MB tmpfs** mounted by `setup.sh` — logs are RAM-backed and
   intentionally lost on reboot

Don't add colour codes or `Console.Title` reads; the former is noise in journald and the
latter throws on Unix.

### Error reporting

Every error goes through `ErrorReporter.Report(e, "what was being attempted")`
(`Helpers/ErrorReporter.cs`). It writes the full exception to the log and sends a short
summary to `ErrorChatId`: the error, the chat, user and message text of the update being
handled, and the top stack frames. The update comes from `ErrorReporter.Current`, which the
update consumer sets and which flows into everything that update dispatches.

- **Report from every catch that handles a failure.** Don't add `Console.WriteLine(e)`, bare
  `LogHelper.Error` or empty catches for errors. A catch for an expected outcome (an admin
  typing an unknown @username, "message to delete not found", a 403 from a user who blocked
  the bot) does not report, and says why in a comment.
- Expected Telegram outcomes (`TelegramErrors`, anything but Other and 429) go to `app.log`
  only, never to the error chat, wherever they are reported from; so do failures while handling
  a command or button in a group the bot may not post in (`BotRights.CannotPost`). A send helper
  (`Bot.Send`, `SendReply`, `SendAsync`) drops them without reporting.
- It never throws and never blocks. It sends through `Bot.Api` directly, not `Bot.Send`, so a
  failing send cannot loop back into it. It is safe on the per-message path.
- `ErrorThrottle` limits the chat to one report per distinct error per 10 minutes (numbers
  are ignored when comparing, so the same failure in many chats counts once) and 20 reports a
  minute. Anything held back is counted in the next report, and is always in the log.

---

## Testing

```bash
dotnet test Enforcer5.slnx               # Debug (NORMAL)
dotnet test Enforcer5.slnx -c Premium    # PREMIUM code paths
```

PostgreSQL tests are skipped unless `ENFORCER_TEST_POSTGRES` holds a connection string; each test
uses a schema of its own. Run them against a scratch database whenever `Storage/` or
a PostgreSQL repository changes.

### Group-chat harness (`tests/Enforcer5.Tests/Harness/`)

`HarnessChat` simulates a supergroup: messages, photos (`SendPhotoAsync`) and button presses
(`PressAsync` on a bot message's buttons, `PressDataAsync` for raw callback data) go through the
real `UpdateHandler.RouteAsync`, command dispatch and command code, against `FakeTelegram` (an
`ITelegramBotClient` that answers from simulated member state, with Telegram's refusals such as 400
"member not found"). It waits for all dispatched work (`Bot.WaitIdleAsync`) and the history queue,
then a scenario checks replies, Telegram calls, Redis hashes, PostgreSQL rows and `Errors`
(everything `ErrorReporter` saw). `ExpireTempbansAsync` runs the tempban expiry check.

It is built for the PostgreSQL rollout and grows with it: every new PostgreSQL feature gets
scenarios here (category `Harness`). Redis is a loose Moq stand-in (reads return nothing, writes
are dropped) except for hashes (`FakeRedisHashes`, `chat.Hashes`) and strings, sets and sorted sets
(`FakeRedisKeys`, `chat.Keys`), which keep their values with expiry, so warn counters, the tempban
schedule, the enforcement journal and the slow lane work and a scenario seeds group settings there.
They need `ENFORCER_TEST_POSTGRES` and are skipped otherwise, as in the Docker build. A request
`FakeTelegram` does not know throws and shows up in `Errors`: add it to the fake when a scenario
needs it.

**Time is simulated** (`FakeClock` behind `Helpers/Clock`). It stands still while an update is
handled and only moves when the scenario says so (`AdvanceAsync`), firing each timer at its due time
once all dispatched work is idle or waiting on the clock. `SendAsync`/`JoinAsync`/`PressAsync` let
time run until their work is done; `Deliver` hands an update over without waiting, for bursts (follow
with `SettleAsync(flush: false)`). New code that waits must wait on `Clock` (`Clock.Delay`,
`Clock.WaitAsync`), never `Task.Delay` or `Thread.Sleep`, or the harness cannot see it waiting.

**Telegram's limits are enforced** (`FakeTelegram.Limits`): going over answers 429, and
`LimitRefusals` lists those; a scenario should end with none. `StartMessageStorm`,
`StartFullStorm` and `StartStorm` inject 429s; `SetBotCanRestrict` takes the bot's rights away;
`CrashAndRestartAsync` drops everything in memory and reloads from Redis. `Group` adds more chats to
the same bot. `SimulatedBot` is the same without PostgreSQL or routing, for the enforcement queue
tests that run in the Docker build.

**Raids** (category `Raid`): `RaidScenarios`, `RaidTelemetryScenarios` (a recorded raid replays with
`RaidReplay`), and **`ChaosScenarios`**: seeded random raids across several groups with storms, lost
rights and crashes, checking every rule after each. It runs 3 seeds by default. **Before pushing a
change to `Helpers/TelegramGateway`, `FloodControl`, `Enforcement/`, `CommandLimiter` or `Raids/`,
run 500:** `enf-sql subprod --run -- tools/chaos.sh 500`. It splits the seeds over several test
processes (seeds cannot share one: the harness takes over static state); each uses up to 5
connections; it runs 2 (`ENFORCER_CHAOS_SHARDS`: 6 made subprod time out on 9 of 500 seeds), about 2.5 s a
seed each. It lists the failing seeds and exits non-zero. A failure names its seed; replay it alone
with `ENFORCER_CHAOS_SEED=<seed>`; `ENFORCER_CHAOS_PROGRESS=<file>` logs each seed as it finishes.

The PostgreSQL tests reuse migrated schemas (`TestPostgres.MigratedSchemaAsync`, emptied between
tests by deleting the rows of the filled tables: TRUNCATE took 0.7 s a test) and turn
`synchronous_commit` off: subprod takes 250-800 ms to flush a commit, which made a single raid
scenario take minutes.

**Before every push:** `enf-sql subprod --run -- tools/prepush.sh`, after committing. It runs the whole suite with
the database in both configs, and the 500-seed chaos run when enforcement, raid or rate limit code changed; push only
when it ends in `READY`. The image build skips every test that needs the database, more than half of them.

**State between tests:** a class that keeps something in a static gets a `ResetForTests` that clears its own state
and nobody else's. `Harness/BotState` finds them by reflection and runs them all before and after each harness, and at
a simulated restart; `BotStateTests` fails for a class with a concurrent collection and no reset. Work that waits on
several things at once uses `Bot.AllAsync`, not `Task.WhenAll`, or the harness moves its clock while one still runs.
`ClockUseTests` fails on real time outside the files it lists.

**A database per test process:** `tools/test-databases.sql` (once, by a superuser) makes `enforcer_test_1` to `_6`, which
`tools/test.sh` and `tools/chaos.sh` give their processes one each. Advisory locks hold for a whole database, so
processes sharing one wait for each other. A process without its own uses the shared one, and the script says so.

**The whole suite with the database:** `enf-sql subprod --run -- tools/test.sh [shards] [config]`
splits the test classes over 6 processes (`ENFORCER_TEST_SHARDS`; subprod's role allows 64 connections
since 2026-11-04), balanced by each class's time in the last run, about 2 minutes against about 5 in one
process. `tools/chaos.sh` stays at 2: its seeds write so much that 6 processes made subprod time out. Keep it there: `Bot.WaitIdleAsync` runs at
every step of simulated time, so anything slow in it is paid per timer (a `Task.Delay(1)` there made
a simulated day cost 6 s).

`tests/Enforcer5.Tests` is MSTest + Moq, matching blackwolf. It reaches the app's internals
through `InternalsVisibleTo`. Without the database the suite runs in about six seconds.

**The Docker build runs the tests** (`Dockerfile`, before `publish`), once per image and so
once per config. A failing test fails the image build, so CI pushes nothing and DeployBot is
not notified. This costs no separate CI job; the CI minute budget is limited, so keep these
tests fast and self-contained: no network, no Redis, no Telegram, no sleeps. Anything slower
belongs in a pre-commit hook, not in the image build.

What is covered, and where to add tests:

- Pure logic: parsing, matching, content-type classification. Test it directly.
- Repositories (`Data/`): test the Redis implementation against a Moq `IDatabaseAsync`.
  `StorageFormat_IsStable` pins the stored layout; changing it needs a data migration.
- Deciding apart from doing: what a command leads to is a pure function in `Models/` (`CommandAccess` who may run it,
  `ModerationCommand` whom, why and how long, `ReportDecisions`), tested without a database; the command looks up,
  acts and answers. `CommandDecisionScenarios` pins the answers end to end. Do the same for a command you change.
- Moderation decisions: handlers that read only from `MessageContext` can be tested by
  building one by hand. Paths that reach `Bot.Api` or `Redis.db` cannot be tested yet.
- `LanguageFileTests`: every literal key used in code exists in `English.xml`, there are no
  duplicate keys, and every command has `hcommand` help. Both checks pass with no exceptions;
  the test has an (empty) known-gaps list that may only ever shrink.
- `CommandRegistrationTests`: every `[Command]`/`[Callback]`/`[Query]` binds exactly as
  `Bot.Initialize` does it, and triggers are unique.

Beyond the unit tests, behaviour against Telegram still needs a manual run against a **test
bot token and a scratch Redis DB**.

Never point a second consumer at production Redis — two instances fight over
`bot:last_update` and double-process every update.

---

## Known issues (do not fix without asking)

- Tempbans in flight at migration time run ~2h long, because their stored expiry keys used
  the old `UtcNow+2h` convention. One-time, deliberate.
- ~330 blocking `.Result` calls and static mutable state throughout. Kept to match
  blackwolf and keep the migration reviewable.
- 51 build warnings, nearly all `CS0168` (unused exception variables) from the original
  codebase's empty catch blocks.
