# Narravo Studio

Local-first AI video recap and storytelling for Windows. Import a video, select an output duration and format, and generate an edited MP4 with narrated storytelling and synchronized captions. The working name is provisional; no trademark or availability check has been performed.

## Product goal

Convert authorized source footage into a coherent short-form Reel or a 5–10 minute recap without requiring manual editing. Unlike a highlight extractor, the application understands the story, produces a grounded narration, selects matching source clips, synchronizes the audio and captions, and renders the final video. Users can later revise selected parts without reprocessing everything.

Initial audience: a single creator running the application on a Windows PC with an NVIDIA RTX 3050. This is not a hosted SaaS, social media downloader, or generative text-to-video service. Only local files the user has permission to reuse are in scope.

## Quick start for Codex

This repository starter is a **planning package**, not a compiled application. Copy its contents into an empty repository (or merge them into your existing repository), then open the repository in Codex. Read `AGENTS.md` first; execute `prompts/PHASE-1.md`, complete its acceptance gate, then execute `prompts/PHASE-2.md`. Both phases are defined in `docs/DEVELOPMENT_PLAN.md`. Do not implement Phase 2 before the Phase 1 gate without explicit approval.

| File | Purpose |
|---|---|
| `AGENTS.md` | Mandatory engineering and agent instructions |
| `docs/DEVELOPMENT_PLAN.md` | Two-phase work breakdown, requirements and completion gates |
| `docs/ARCHITECTURE.md` | Solution layout, persistence, interfaces, checkpoint and security design |
| `docs/VIDEO_PIPELINE.md` | Scene detection, story, timeline, captions, render and QC algorithms |
| `docs/AI_PROVIDERS.md` | Gemini, OpenAI, Gemini TTS, prompts, privacy and spending guardrails |
| `docs/UX_SPEC.md` | Native WPF workflow, controls and states |
| `docs/TESTING_RELEASE.md` | Automated tests, real-media smoke tests, installer and release checklist |
| `docs/PROGRESS.md` | Living implementation log and outstanding evidence |
| `contracts/` | Versioned JSON contracts and provider-neutral configuration |
| `examples/` | Synthetic example response objects, no real media |
| `prompts/` | Copy-ready Codex implementation prompts |

## Decisions and boundaries

| Area | Decision |
|---|---|
| Desktop | C# WPF, .NET 10 LTS, Windows 11 x64 baseline |
| Architecture | MVVM, layered modular solution, dependency injection; no application server |
| UI | Native WPF Fluent-style resources; CommunityToolkit.Mvvm; WPF UI optional after compatibility check |
| Database | SQLite + EF Core; migrations, local workspace |
| Media | FFmpeg/FFprobe external executables; LibVLCSharp.WPF preview |
| Local speech | Whisper.net; CPU required; CUDA optional |
| Vision | FFmpeg scene detection; OpenCvSharp; ONNX Runtime optional in Phase 2 |
| Video understanding | Gemini API, economical multimodal model, configurable |
| Story and clip planning | Gemini by default; OpenAI optional and explicitly budgeted |
| Narration | Gemini TTS only; no automatic substitution |
| Networking | HttpClient, provider-specific adapters, no mandatory SDK |
| Rendering | H.264 NVENC where functional, otherwise CPU libx264; AAC; MP4 |
| Storage | Local filesystem; no S3, AWS, Redis, Docker, Python or web frontend required |
| Secrets | Windows DPAPI CurrentUser or Credential Manager, never plain text |
| Tests | xUnit, fixture-driven and fake providers; Windows native integration tests |

## Output profiles

| Profile | Size | Target durations | Narration |
|---|---|---|---|
| Reel/Short | 1080×1920 | 30, 60, 90, 180 sec | Fast, clear hook and payoff |
| Recap | 1920×1080 | 300, 600 sec | Full narrative with chronological continuity |
| Preview | 540×960 or 960×540 | Same timeline | Lower-resolution review render |

Default: 60-second Reel, English narration, economical Gemini mode, phrase captions, no music unless a local licensed track is selected. User can select a different output profile. Durations are targets, not reasons to fabricate or repeat material; fail or propose a shorter target if evidence is inadequate. Shorter sample clips are allowed in development test mode only.

## Typical workflow

1. Import a local video; validate streams, duration, available disk and media tools.
2. Select profile, style, language, narrator, subtitle theme and AI mode. Review estimated external usage and consent to sending selected data.
3. Generate: detect scenes, extract evidence, transcribe, analyze, write script, synthesize speech, build timeline, align captions, render and validate.
4. Preview output and inspect source-linked storyboard, warnings and usage. Export MP4, SRT, ASS, script and optional timeline JSON.
5. In Phase 2, revise scenes or narration and rerender only affected work; generate variations and batch jobs.

## Cost strategy

Free-first is a policy, not a promise that a provider will charge nothing. Free-only mode (default) permits only a separately verified free-tier Gemini project/model, including TTS; if unverified, blocked, or quota exhausted, the job pauses. OpenAI API billing is separate from ChatGPT; paid OpenAI usage is disabled by default. Never assume an API key is free or that an application can enforce provider-side spend. See `docs/AI_PROVIDERS.md` for reservation, unknown-cost, quota and usage rules. Local media processing consumes hardware, disk and electricity.

## Prerequisites (after Codex implements bootstrap)

- Supported Windows 11 x64, .NET 10 SDK, Git, adequate SSD space, current GPU driver if using acceleration.
- A trusted FFmpeg/FFprobe build with required filters, libass, AAC and H.264 encoders; `libx264` CPU fallback must be present or installer must clearly require it. Review distribution licenses before bundling.
- Compatible LibVLC native runtime and Whisper.net native runtime/model. Base or small multilingual Whisper model as initial benchmark; CPU fallback. Downloads must be user-approved, checksummed and resumable.
- Gemini API key: https://aistudio.google.com/api-keys . Verify plan/model eligibility and quota at https://aistudio.google.com/rate-limit .
- Optional OpenAI API key: https://platform.openai.com/api-keys . Enable paid mode only deliberately.

Planned commands (not available until implementation):

```powershell
dotnet restore NarravoStudio.sln
dotnet build NarravoStudio.sln -c Release --no-restore
dotnet test NarravoStudio.sln -c Release --no-build
dotnet run --project src/NarravoStudio.Desktop
# CLI smoke and diagnostics; no cloud calls unless explicitly opted in
dotnet run --project src/NarravoStudio.Cli -- doctor
dotnet run --project src/NarravoStudio.Cli -- generate --input .\sample.mp4 --profile reel --duration 60 --provider gemini --mode free-only --output .\output --allow-cloud
```

CLI reads the same settings/secrets and services as the desktop. Use an existing configured key, never supply secrets on the command line. CLI requires separate consent flag for cloud data transfer; any paid run also requires explicit budget authorization. Provide `--dry-run` and `--fake-providers` options. Codex must update commands if implementation differs.

## Phase gates

- **Phase 1:** A reproducible Windows build, complete automatic pipeline, valid 1080p portrait and landscape outputs, real Gemini smoke evidence, optional OpenAI adapter verified separately, correct cost blocking, failure recovery and tests.
- **Phase 2:** Phase 1 preserved; smart reframing, selective regeneration, multi-output/batch, professional UI, performance evidence, signed-or-explicitly-unsigned installer, licenses and operational documentation.

## Usage rights and privacy

Process only footage, music, fonts and voices whose intended use is authorized. AI narration does not grant rights to underlying footage. Disclose AI narration where required. Free-tier cloud requests can have different data-use terms than paid requests; do not send confidential or sensitive videos without appropriate approval. Do not create features for bypassing platform restrictions, copyright detection or DRM.

## Reference documentation

Provider availability, SDKs and rates change; verify before selecting model IDs and package versions. Reviewed 2026-12-15; account-specific eligibility and actual Windows runtime performance are unverified.

- [Gemini video understanding](https://ai.google.dev/gemini-api/docs/video-understanding), [speech generation](https://ai.google.dev/gemini-api/docs/speech-generation), [structured output](https://ai.google.dev/gemini-api/docs/structured-output), [pricing](https://ai.google.dev/gemini-api/docs/pricing), [rate limits](https://ai.google.dev/gemini-api/docs/rate-limits), [terms](https://ai.google.dev/gemini-api/terms)
- [OpenAI Responses API](https://developers.openai.com/api/reference/responses/overview), [structured outputs](https://developers.openai.com/api/docs/guides/structured-outputs), [pricing](https://developers.openai.com/api/docs/pricing)
- [.NET Windows](https://learn.microsoft.com/en-us/dotnet/core/install/windows), [WPF](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/), [MVVM Toolkit](https://learn.microsoft.com/en-us/dotnet/communitytoolkit/mvvm/)
- [FFmpeg documentation](https://ffmpeg.org/documentation.html), [filters](https://ffmpeg.org/ffmpeg-filters.html), [legal](https://ffmpeg.org/legal.html), [Whisper.net](https://github.com/sandrohanea/whisper.net), [LibVLCSharp](https://github.com/videolan/libvlcsharp)
