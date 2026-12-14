# Testing, validation and release

Use xUnit and deterministic fixtures. Test-only fake AI providers and recorded sanitized responses must be clearly labeled. Default automated test suite performs no external calls. Build/test on Windows x64 with .NET 10; Linux may run portable core tests but cannot prove WPF/native behavior. Record commands, actual exit codes and environment. No claims of success without evidence.

## Test matrix

| ID | Test | Expected |
|---|---|---|
| T01 | New workspace / migrations / reopen / delete | Valid persistence, linked original untouched |
| T02 | Malformed media, no video, too big, insufficient disk, Unicode/space path | Safe actionable errors; no unauthorized deletion |
| T03 | VFR, rotated portrait, silent, mono/stereo, multiple audio streams | Correct normalized mapping and valid outputs; silent transcript empty |
| T04 | Scene boundary detection / long static scene / short shots | Sorted source coverage, stable IDs, bounded sample count |
| T05 | Transcript overlap / empty audio / multilingual timing | Deduplicated ordered timestamps within source bounds |
| T06 | Provider fake HTTP: 200 valid, malformed JSON, refusal, incomplete, 401, 403, 429, 5xx | Typed errors, bounded retry, valid cache only |
| T07 | Unknown scene/evidence IDs, out-of-bounds timestamps, negative times, model prompt injection | Reject, no command or file execution, bounded repair |
| T08 | PCM MIME/rate/bit depth mismatch, empty audio, truncated audio | Reject invalid TTS; no alternate voice; actual sample duration |
| T09 | Timeline quantization, multiple beats, insufficient footage, long/short script | No gaps, correct duration; NeedsReview when infeasible |
| T10 | Caption alignment / low confidence / non-Latin / escaping ASS | Actual cues monotonic, no fake word highlighting or markup injection |
| T11 | Render landscape/portrait and all configured durations from synthetic fixtures | H.264/AAC, 1080p, 30fps, decode, duration/QC pass where feasible |
| T12 | NVENC unavailable / runtime failure | Real probe and CPU fallback, warning; no false GPU claim |
| T13 | Free mode unverified tier / paid model / missing consent / quota | No external dispatch; actionable block |
| T14 | Concurrent budget reservation, stale price, unknown billed timeout | Fail closed, retain reservation; no automatic duplicate paid call |
| T15 | Cancel during FFmpeg / HTTP / retry; kill app mid-stage | Processes stop, validated checkpoints survive, unknown calls journaled |
| T16 | Cache hash change / missing artifact / second variant | Correct invalidation, compatible analysis reused |
| T17 | API key redaction / DPAPI / malicious path or junction / export overwrite | No leak, path escape or silent overwrite |
| T18 | UI interaction during render / keyboard / DPI / playback | Responsive, accessible, actual preview |
| T19 | Real Gemini analysis + story + TTS end-to-end | Actual authorized media output, usage evidence, manually reviewed |
| T20 | Optional real OpenAI story with approved budget | Valid structured script and recorded usage; otherwise unverified |
| T21 | Phase 2 edit and revision rollback | Other narration hashes unchanged, correct reflow |
| T22 | Phase 2 crop tracking / no subject / multi-subject | Stable crop or safe fallback, override retained |
| T23 | Phase 2 batch and multiple variants | Durable queue, no duplicate work, cost policy preserved |
| T24 | Phase 2 clean install / upgrade / uninstall | Native dependencies work; user project data preserved |

## Fixtures and reproducible smoke

Create synthetic video with FFmpeg color/testsrc scenes, visible scene numbers, varied shot lengths and optional generated tones or creator-owned spoken audio. Include one silent, one VFR, one rotated source, one path containing Unicode and spaces. Generate fixtures via checked-in PowerShell scripts with expected timings; do not commit large video files or copyrighted movies. For narrative tests use creator-owned or public-domain footage with verified rights and known story, including at least one mostly visual clip. A synthetic color clip is not evidence of semantic recap quality.

Planned commands (update to match implementation):

```powershell
dotnet restore NarravoStudio.sln
dotnet build NarravoStudio.sln -c Release --no-restore
dotnet test NarravoStudio.sln -c Release --no-build
pwsh ./scripts/New-TestFixtures.ps1
dotnet run --project src/NarravoStudio.Cli -- doctor
dotnet run --project src/NarravoStudio.Cli -- generate --input ./fixtures/story.mp4 --profile reel --duration 60 --fake-providers --output ./artifacts/fake
# After configuring a verified free-tier project, consent, and authorized local media:
dotnet run --project src/NarravoStudio.Cli -- generate --input ./fixtures/owned-story.mp4 --profile reel --duration 60 --mode free-only --provider gemini --allow-cloud --output ./artifacts/live
```

Use explicit test mode for short fixture durations; never expose fake production result as success. Run 5/10-minute live outputs with sufficient authorized source after consent and quota preflight. If free quota exhausted, record blocked, preserve checkpoints and resume later manually. Do not switch to paid automatically. OpenAI live test requires separate explicit authorization.

## QC rubric and acceptance

Rate each dimension 1–5 on representative real outputs: grounded factual accuracy, narrative coherence, visual relevance, voice intelligibility/consistency, caption accuracy/readability, pacing and editing continuity. Aim for at least 4 in all dimensions, zero known invented facts, no clipped speech or severe sync issues. Report timestamped defects and manual reviewer comments. Automated gates: output exists/nonzero and decodes; correct resolution/aspect/codec, 30fps; duration tolerance max(1s, 2%); endpoint drift <=100ms accounting for codec delay; clips and captions within validated bounds; no missing assets; warnings surfaced. Manually inspect at start/middle/end and several transitions. Do not claim automatic semantic validation guarantees factual correctness.

## Benchmark report template

Machine/OS, CPU/RAM, GPU model and VRAM/driver, storage, .NET/native tool versions, source length/resolution/codec/hash, output profile/length, selected AI models/voice, stage wall clock, peak RAM/VRAM (if measured), bytes of temp/cache/export, request counts/token/other units, price snapshot, estimated known cost and unknown reservations, cache hits, errors/warnings, QC rubric. Compare CPU vs actual hardware encode; do not fabricate speedup. Use actual available RTX 3050 variant and driver; no assumed VRAM.

## Packaging (Phase 2)

Use `dotnet publish` Windows x64 self-contained or documented desktop runtime dependency (choose after testing). Native FFmpeg, LibVLC, Whisper packages must be compatible and correctly licensed. Prefer portable distribution plus Inno Setup or equivalent Windows installer if license/redistribution permits. Pin versions and checksums; avoid downloading executable files without user approval. Document model download/size, trusted source and checksums. FFmpeg build flags can change GPL/LGPL obligations; review actual distributed build and provide corresponding notices/source or external user-installed dependency as appropriate. Review codecs, model, native runtime, font and music terms. Include third-party notices and SBOM, never bundle keys. Store app binary separate from mutable projects/settings. Installer handles upgrade and uninstall without deleting projects; explicit separate cleanup option. Verify offline launch and existing local playback (new cloud generation requires Internet). Sign only with authorized certificate; label unsigned and explain Windows warnings otherwise.

## Release completion report

Include exact version/commit, build/test command output, Windows screenshots/manual checks, sample output paths/hashes and QC results, native versions, supported formats, known blockers, measured costs, security/privacy and license review, installer hash and install test. Update README and PROGRESS; report omitted/unverified criteria honestly. Phase gates defined in DEVELOPMENT_PLAN.
