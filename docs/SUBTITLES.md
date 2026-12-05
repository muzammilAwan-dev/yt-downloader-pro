# YouTube subtitles: how they behave and how the host handles them (step 4.8)

Why this file exists: the first subtitle fixes (`--sleep-subtitles 5`, then `--sub-langs "en.*"`, then a fixed list) each failed on some video.
The behaviour below is what the yt-dlp maintainers and users report; the design follows from it.

## The three kinds of track

| Kind | What it is | yt-dlp key | Rate limited? |
|---|---|---|---|
| uploaded | made by the creator, possibly in several languages | `en`, `es`, `en-GB`, ... (in `subtitles`) | no |
| auto (original) | machine captions in the video's own language | `<lang>-orig`, for example `en-orig` (in `automatic_captions`) | no |
| translated | machine captions machine-translated into another language, 100+ offered per video | `en`, `fr`, `pt-en-US`, ... (in `automatic_captions`; the track URL carries `tlang=`) | **yes: HTTP 429** |

Sources (yt-dlp issue #13831 and its maintainer comments; yt-dlp PO Token Guide; a field report on timedtext 429 and browser impersonation):
* the 429 hits **translated** tracks only; uploaded tracks and original-language machine captions are not affected;
* YouTube's default English machine captions are now `en-orig`; plain `en` on a non-English video resolves to a **translation** (so a fixed list with `en` can still 429);
* translated tracks need roughly a minute (maintainers got success after waiting at least 60 s, fewer seconds still 429'd), or fresh browser cookies;
* subtitle downloads ignore `--retries`, and one failed subtitle makes yt-dlp stop the whole download with exit code 1: **the video is lost too**;
* downloading one language per run keeps one refusal from aborting the others;
* the `web` client needs a PO token for subtitles (PO Token Guide); the default clients we use did not in the logs we have.

## What the host does (steps 4.8a to 4.8c)

1. `list_subs`: one `yt-dlp -J --skip-download` run; `SubtitleCatalog` sorts the tracks by the three kinds (a track whose URL has `tlang=` is translated; no URL = treated as translated, the safe side) and picks the default:
   the uploaded track in the video's language, else the machine original, else the first uploaded track. A translated track is never the default.
2. The extension shows the tracks as a list; the user ticks any number (translated ones sit in a "slow, about a minute each" group).
3. `SubtitlePlanner`: uploaded and original tracks go in **one** yt-dlp run (one extraction, no sleep); **every translated track gets its own run** with `--sleep-subtitles 61`, two seconds after the previous run.
4. (4.8b) The video downloads in its own process without subtitle flags, the subtitle runs go in parallel; when both end, ffmpeg adds the tracks that arrived. A failed track never fails the video; the card shows one line and a warning.

## Verification record (2026-12-04)

| Question | Result |
|---|---|
| Do our engine builds support browser impersonation (curl_cffi), which timedtext may require? | Yes for the standalone builds we download (`yt-dlp.exe`, `yt-dlp_macos`, `yt-dlp_linux`, see `EngineCatalog`): yt-dlp's README lists impersonation as included in most builds except the zipimport `yt-dlp`, the 32-bit Windows build and one musl build. **Owner check:** `yt-dlp --list-impersonate-targets` in the engine folder should list targets that are not "unavailable". |
| Can the listing's info JSON be reused for the subtitle runs (`--load-info-json`) to save one extraction? | **Not verified, not used.** yt-dlp documents the option, but nothing found says the signed subtitle URLs stay valid or that the subtitle options work from a loaded file, and this sandbox cannot reach YouTube. The design does not need it: 3 extractions per video (list, video, subtitles) instead of 2. **Owner check (optional):** `yt-dlp --skip-download --write-info-json -o info URL`, then `yt-dlp --load-info-json info.info.json --skip-download --write-subs --sub-langs en --convert-subs srt`; if the subtitle file appears, tell us and a later step can use it. |
| Does `--convert-subs srt` work together with `--skip-download`? | Widely used combination; not run here. First real run in step 4.8b confirms. |
