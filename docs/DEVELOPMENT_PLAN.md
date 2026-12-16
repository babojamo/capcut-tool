# Two-phase development plan

Status: proposed baseline, not implemented. Tasks below are work packages within exactly two phases, not separate release phases. IDs are used in progress and test reports. Prioritize an end-to-end vertical slice with synthetic media before expanding breadth. Do not request real paid API calls just to complete an automated test.

## Phase 1 — Functional end-to-end desktop MVP

**Outcome:** install development prerequisites, open WPF, import local footage, and create an editable CapCut project containing source-linked cuts, narration, captions, and required media. Narravo prepares and validates the timeline; CapCut is the final editor and renderer.

| ID | Work package and implementation requirements | Completion evidence |
|---|---|---|
| P1-01 | Scaffold solution, projects, package management, .NET SDK pin, nullable, analyzers, DI, app settings, SQLite, migrations, Serilog, CLI, xUnit; document Windows build and setup. | Restore/build/test; empty workspace opens and migrates. |
| P1-02 | Desktop shell, Projects/New Project/Studio/Queue/Settings/Usage views; import file dialog, validation, output settings, preview, progress, cancellation, resume, export. Implement accessibility and responsive UI. | Windows launch and user workflow screenshots or manual test notes. |
| P1-03 | Media doctor: verify FFmpeg/FFprobe, filters, codec, native LibVLC, Whisper model; run actual NVENC encode probe and CPU fallback. Handle rotation, VFR, missing audio, file paths, disk; local immutable source copy default. | Fixture media inspection and CPU/GPU probe results. |
| P1-04 | Source fingerprint, proxy, shot detection, representative frames, transcription with timestamps, scene/transcript association; chunked long-video analysis data. | Valid deterministic scene manifest and audio-less fixture. |
| P1-05 | Gemini video/keyframe analysis, optional OpenAI narrative adapter, typed JSON contracts, validation, prompt versioning, safe cloud upload and cleanup, rate limits, timeouts, cancellation, provider errors; key storage and model selection. | Fake HTTP tests; one live Gemini sample; optional live OpenAI when expressly authorized. |
| P1-06 | Story generator: source-grounded hook, chronological story beats, English/Tagalog narration, evidence ID references, duration-aware word budget, storyboard candidates, up to two bounded semantic repairs. | Valid scripts in both languages; reject hallucinated scene IDs and unsupported claims. |
| P1-07 | Gemini TTS single-voice engine; configurable voice/language/style; narration chunks, PCM/audio response validation, WAV normalization, measured durations, retry and cache. No other narrator. | Real synthesized narration from authorized sample; audio duration confirmed. |
| P1-08 | Deterministic EDL builder: source bounds, frame/sample scheduling, clip selection per beat, limited repeats, fit/pad portrait, script shortening when needed, renderable cuts. Align actual speech locally, produce SRT and ASS. | No timeline gaps, source overruns or accumulating subtitle drift. |
| P1-09 | Build an editable CapCut draft with source footage, separate narration/music tracks, editable captions, bundled/relinkable media, sidecars, structural QC, and safe folder export/install. | Reopen in CapCut; verify tracks/captions remain editable and media relinks after moving the folder. |
| P1-10 | Persisted jobs/checkpoints, single-worker queue, pause/resume, cache invalidation, informational usage journal, bounded retries for provider responses and disk cleanup; add usage UI. | Crash/resume, provider 429, cancel, unknown-outcome replay and usage reporting tests. |
| P1-11 | Run end-to-end test matrix; docs and setup scripts; capture benchmark on available Windows hardware; update PROGRESS. | Acceptance gate below, explicit gaps if unavailable. |

### Phase 1 UX and feature scope

- New project supports one source video; import MP4/MOV/MKV/WebM if FFmpeg can decode. Default max input 120 minutes, 20 GiB configurable after free disk check. Output target must not exceed available story material; user can select shorter duration when needed.
- Output profiles 9:16 and 16:9, 30fps CapCut timelines, editable captions, SRT + ASS + script and optional timeline. Narravo does not encode a final MP4. Basic portrait fit with pad/blur or conservative center crop; never promise smart tracking in Phase 1.
- English and Tagalog narration using the selected Gemini TTS model. Styles: recap, documentary, lively. Automatic duration estimates a target from confident, evidence-linked scenes, bounded to the selected format. Music optional local authorized track, default off; no remote music provider.
- Project progress per actual stage; allow cancellation, resume, retry and inspect warnings. Simple storyboard read-only preview. No complex drag timeline in Phase 1.
- Configured credentials enable provider calls without local consent, quota, billing-mode, or spending gates. Disclose data transfer and provider billing/account limits. If Gemini TTS is unavailable, pause; no fake success. OpenAI calls use the configured OpenAI credential and may incur charges.

### Phase 1 acceptance gate

1. Windows x64 Release build/test passes; app launches, can create, reopen and delete a sample project safely.
2. Synthetic fixture end-to-end runs without real API calls using clearly labelled test providers; generated CapCut draft structure validates, including portrait, landscape, silent input, VFR and non-ASCII paths. Fake output is not a substitute for real AI smoke.
3. Real authorized source yields 60-second Reel and 5-minute recap using Gemini analysis/story/TTS and local media pipeline. Run 10-minute output on adequate source as well (can reuse source analysis). Record actual narration, output lengths, dimensions and QC. 30/90/180-sec modes covered through deterministic fixture tests; smoke at least one additional short profile if quota allows.
4. For feasible source and target, timeline duration error no more than max(1s, 2% of requested duration); if outside, job is NeedsReview, not Completed. No timeline gaps or source interval overruns. Narrator intelligible, no clipped speech, captions follow actual narration; verify representative cues manually at start/middle/end in CapCut.
5. Manually inspect story for grounded claims, meaningful beginning/middle/end and semantically relevant footage; score by testing rubric. No unsupported details. Use evidence IDs. No excessive repeated clips unless explicitly accepted.
6. Ensure no secret leaks and clear provider data disclosure. Simulate missing key, unavailable model, provider 429, HTTP failures and ambiguous outcomes. Show recoverable errors and persisted checkpoints. No automatic provider swap.
7. Resume interrupted job without repeating valid completed analysis/TTS; cancel kills child processes; restart recovers stale state. A second variant reuses compatible analysis. No UI freeze during generation.
8. OpenAI adapter contract tests pass; live OpenAI sample uses the configured credential and is opt-in at run selection. Required Gemini live/Windows gates cannot be waived silently. If not possible in Codex, provide commands and exact verification checklist and wait for owner acceptance before Phase 2.

## Phase 2 — Production-ready personal desktop studio

**Outcome:** preserve automatic generation and turn the MVP into a reliable daily-use CapCut project studio with richer edits, practical queue, selective revisions, quality improvements and Windows distribution. No hosted services required.

| ID | Work package and implementation requirements | Completion evidence |
|---|---|---|
| P2-01 | Professional studio layout; source preview and CapCut storyboard/timeline with source clips, narration, subtitles, optional music, seek, selection, trim and replace; undo/redo; revision persistence. | Edit a segment then rebuild the draft; restart retains revision. |
| P2-02 | Smart portrait crop: face/subject detection and tracking with OpenCV/optional licensed ONNX model; shot-boundary reset, smoothing, confidence fallback, manual crop anchor. | Multi-subject, moving subject, no-face and low-confidence fixtures; no crop jitter. |
| P2-03 | Improve scene/story quality: adaptive frame sampling, targeted video chunks for ambiguity, evidence-aware selection, hook, pacing, optional quality review with bounded cost. | Before/after evaluation on licensed fixtures; retain chronological consistency. |
| P2-04 | Narration editing and voice preview/library: rewrite/replace segments, regenerate only changed synthesis, audio continuity, measured duration reflow; subtitle editor, phrase/word highlight where timing confidence supports it. | Unchanged audio hash retained, timeline/captions rebuilt correctly. |
| P2-05 | Multiple outputs per source, batch queue, prioritize/reorder/pause between calls, duplicate project settings, 9:16/16:9 variants, optional multi-language and series where validated. | Two variants reuse analysis; batch recovers after restart. |
| P2-06 | Reusable channel profiles, brand/font/color safe areas, subtitle presets, local music library with rights metadata, project-level style overrides. | Template reuse and export output correctness. |
| P2-07 | Informational cost analytics, project usage summary and CSV, disk cache visibility/pruning, bounded concurrency and performance tuning for RTX 3050 and CPU. | Measured benchmark and cache hit metrics. |
| P2-08 | Harden Windows deployment: pinned native dependencies, checksums, reproducible publish, installer/portable package, uninstaller preserves projects, dependency/model setup, licenses/SBOM, signing if available. | Install on clean supported Windows x64, offline launch, upgrade/uninstall test. |
| P2-09 | Full regression, accessibility, resilience, media compatibility, security and release docs. | Phase 2 gate, release artifact manifest and evidence. |

### Phase 2 acceptance gate

- All Phase 1 gates remain passing. At least one real long and short video generated through the production UI.
- Change a narration segment and one visual clip; only invalidated work reruns. Retain other TTS files and analysis hashes; no hidden charges. Caption/timeline durations update consistently. Revert restores saved revision.
- Smart crop retains important subjects when confident, otherwise uses visible safe fallback; manual override persists. Subtitle safe areas and readable fonts validated at 1080p and small preview.
- Generate two formats plus another queued source, cancel and resume; verify no duplicate jobs or repeated completed calls.
- Test clean install, startup, native dependency discovery, offline preview of prior exports, update preserving project DB, uninstall preserving user files, provider data disclosure and usage reporting. No new mandatory services.
- Record real machine specs, wall clock per stage, CPU/GPU, memory, disk, API requests and cost estimates for benchmark samples. Do not invent speed targets before baseline; improve bottlenecks with measured evidence.
- User documentation, dependency license review, reproducible Release commands, installer checksums and known limitations. Sign only with authorized signing credentials; otherwise explicitly label unsigned.

## Out of scope for both phases

Hosted SaaS, billing subscriptions, authentication, user tracking/telemetry by default, public publishing automation, YouTube downloaders, trend discovery, generative video, face cloning, DRM circumvention, paid music/stock, support for other OS, third-party AI/TTS providers. Add only by explicit new scope approval, not as a hidden third phase.
