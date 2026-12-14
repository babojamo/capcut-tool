# Desktop UX specification

Use WPF with compact, familiar desktop editor conventions. Native title bar or accessible custom chrome, restrained dark/light themes, consistent 4/8px spacing, Segoe UI, quiet borders, one accent color, no large gradient cards. Design for 1366×768 minimum practical screen and 100–200% DPI; support resize, keyboard navigation and focus indicators. Use virtualization for large scene/job lists. Bind view models to typed observable state; no database or FFmpeg in code-behind.

## Views

| View | Phase 1 | Phase 2 |
|---|---|---|
| Projects | Search/sort, new/open/rename, last status, delete confirmation, open folder | Duplicate configuration, variants, filters |
| New Project | Local file import, source metadata, profile, target duration, style, language, voice, caption preset, AI mode, cost/consent preflight | Saved channel profiles, richer template preview |
| Studio | Source/result preview, read-only storyboard and narration, progress and QC, export | Source/result panes, adjustable timeline, trim/replace, narration/caption editor, undo/redo |
| Render Queue | Single active job, queued, progress, cancel/pause/resume/retry, error info | Batch, reorder, priority, quota scheduling |
| Settings | Media/model paths, doctor, API credentials, model/voice selection, free-only/paid mode, budget and privacy | Model management, advanced performance/cache controls |
| Usage | Per-job calls/tokens, cost estimate, unknown reservations, quota warnings | Filterable summaries, CSV, cache metrics |
| Templates | Built-in output/story/caption presets | Editable reusable brand/channel templates, licensed music library |

## New project flow

1. Import video via file picker or drag/drop. Show duration, resolution, file size, audio availability, disk estimate, warnings; reject invalid input before generation. Local preview should work without cloud credentials.
2. Select Reel 9:16 (30/60/90/180s) or Recap 16:9 (5/10m). Default Reel 60s. If requested output longer than source or material insufficient, offer shorter target; never promise meaningful generation from arbitrary short clips.
3. Style: cinematic recap, documentary, energetic short. English baseline; show only validated additional languages. Voice dropdown uses verified Gemini voices with style description. Preview button discloses cost and requires same policy; no fake audio. Caption theme (phrase, minimal, off); optional music file with rights confirmation.
4. Processing mode: Free-only default (Gemini analysis/story and TTS); paid-enabled (Gemini analysis, Gemini/OpenAI script, Gemini TTS). Show selected exact model and tier, cloud data scope, quota, estimated upper bound and potential unknown charges. Confirm rights and cloud data consent before first transfer. If free project/model cannot be verified, Generate is blocked with setup instructions.
5. Generate creates persisted job and navigates to Studio/Queue. Show actual stage, completed artifacts, elapsed time, cancellable status, quota pause and actions. Avoid fabricated percent or ETA. Preserve completed work.

## Studio layout

```
+-----------------------------------------------------------------+
| Project / revision             [Save] [Generate] [Export]       |
+----------+------------------------------------+-----------------+
| Projects | Source / Result preview             | Inspector       |
| Studio   |                                    | Profile / voice |
| Queue    |     16:9 or 9:16 canvas             | Captions        |
| Settings |                                    | Warnings / cost |
| Usage    | [Play] [seek] 00:00 / 01:00          |                 |
+----------+------------------------------------+-----------------+
| Storyboard / Timeline (Phase 1 read-only; Phase 2 editable)      |
| Video clips  [clip 1][clip 2][clip 3]                            |
| Narration    [beat 1      ][beat 2   ]                           |
| Captions     [cue][cue][cue][cue]                                |
| Music        [optional track]                                   |
+-----------------------------------------------------------------+
| Stage status / selected clip time / GPU status / job cost        |
+-----------------------------------------------------------------+
```

Phase 1 can use a virtualized storyboard table instead of a true timeline; rows show thumbnail, source range, output range, evidence, narration, audio duration and warnings. LibVLC preview displays actual exported video, supports play/pause, seek, volume and aspect. Use native player lifecycle and test WPF airspace; render captions into preview rather than relying on untested WPF overlays. No playback on missing media. Phase 2 selection/seek sync, zoom/scrub, trim within validated source interval, replacement from eligible scenes, crop anchor, cue text edits, narration regenerate; each save creates revision, undo/redo restores state. Render from saved validated timeline; never allow invalid overlaps or out-of-bounds trims.

## UI states and errors

Empty, loading, ready, queued, running, cancelling, paused, blocked, failed, needs review, completed. Each actionable error includes short reason, recovery and optional sanitized details. Missing tool → doctor/setup; quota → resume after reset/verify; unsupported model → choose supported config; cost → review authorization; evidence insufficient → shorten/review; render → CPU fallback or retry; QC fail → inspect output/report. User can export NeedsReview preview only after acknowledging warning; completed status reserved for passed QC. Do not log/display raw key, full provider response or unconsented source content in diagnostic export. Clear API credentials action removes secret, not generated project data.

## Accessibility and visual verification

Keyboard access for navigation, Generate, Cancel, Export; screen-reader names and tooltips; focus order and high-contrast resources; no status communicated only by color; visible caption safe zones. Validate at 1366×768, 1920×1080 and 150% DPI. Preserve UI state on restart; no auto playback or auto cloud calls on launch. Capture actual Windows screenshots for implementation evidence, not fabricated mockups.
