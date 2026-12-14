# Architecture and data design

## Solution layout and dependency directions

```
NarravoStudio.sln
Directory.Build.props / Directory.Packages.props / global.json
src/
  NarravoStudio.Domain/          # entities, value objects, enums, invariants
  NarravoStudio.Application/     # use cases, contracts, pipeline orchestrator
  NarravoStudio.MediaEngine/     # FFmpeg, FFprobe, scene detection, timeline, captions, QC
  NarravoStudio.AI/              # Gemini/OpenAI/TTS adapters, local Whisper, prompts
  NarravoStudio.Infrastructure/  # EF Core, file system, secret store, usage, logging
  NarravoStudio.Desktop/         # WPF views, viewmodels, DI, navigation
  NarravoStudio.Cli/             # doctor, generate, resume, dry-run, fake fixture
tests/
  NarravoStudio.UnitTests/
  NarravoStudio.IntegrationTests/
  NarravoStudio.WindowsTests/
 scripts/                        # bootstrap, fixtures, verify, publish
 installer/                      # Phase 2
 docs/ contracts/ examples/ prompts/
```

Domain and Application target net10.0 where possible. Desktop targets net10.0-windows and x64. Windows-specific adapters may target net10.0-windows; keep pure tests portable. Application depends on Domain; MediaEngine/AI/Infrastructure depend on Application and Domain; Desktop/CLI compose adapters. No adapter-to-adapter cyclic dependencies. Use composition root to inject media tools into AI if needed. Use central package versions and lock files; pin actual validated versions, not speculative numbers.

## Contracts (illustrative C# signatures)

```csharp
public interface IMediaProbe { Task<MediaInfo> ProbeAsync(string path, CancellationToken ct); }
public interface ISceneDetector { Task<SceneManifest> DetectAsync(SourceAsset asset, CancellationToken ct); }
public interface ITranscriber { Task<Transcript> TranscribeAsync(AudioAsset audio, CancellationToken ct); }
public interface IVideoAnalyzer { Task<AnalysisResult> AnalyzeAsync(AnalysisRequest request, CancellationToken ct); }
public interface IStoryGenerator { Task<StoryScript> GenerateAsync(StoryRequest request, CancellationToken ct); }
public interface IVoiceoverProvider { Task<VoiceAudio> SynthesizeAsync(VoiceRequest request, CancellationToken ct); }
public interface ITimelineBuilder { EditDecisionList Build(TimelineRequest request); }
public interface ICaptionAligner { Task<CaptionTrack> AlignAsync(AlignmentRequest request, CancellationToken ct); }
public interface IVideoRenderer { Task<RenderResult> RenderAsync(EditDecisionList timeline, IProgress<StageProgress> progress, CancellationToken ct); }
public interface IQualityValidator { Task<QualityReport> ValidateAsync(RenderResult result, CancellationToken ct); }
public interface ISecretStore { Task<string?> ReadAsync(string key, CancellationToken ct); Task SaveAsync(string key, string value, CancellationToken ct); }
public interface IUsagePolicy { Task<UsageReservation> ReserveAsync(UsageRequest request, CancellationToken ct); }
```

Interfaces belong to Application except pure domain policies. Requests/results are typed and validated. Provider adapter receives a policy-guarded HTTP client or coordinator; no unrestricted bypass. Cancellation must reach native process, HTTP, file I/O and polling. Use typed errors: InvalidInput, DependencyMissing, DiskFull, CloudConsentRequired, CredentialsMissing, ModelUnavailable, QuotaExceeded, RateLimited, BudgetExceeded, UnknownCharge, InvalidProviderResponse, UnsafeContent, InsufficientEvidence, NeedsReview, Cancelled, RenderFailed. Include retryability, safe human message, correlation ID and stage, not credentials or raw private content.

## Workspace

Config/SQLite/logs under `%LOCALAPPDATA%/NarravoStudio/`; configurable media workspace default `%USERPROFILE%/Videos/NarravoStudio/` (resolve known Windows Videos folder rather than assuming path). Settings store no secrets; model assets stored separately, with version/license/checksum. Avoid source copies only with explicit linked-source setting and hash validation.

```
Projects/{project-guid}/
  source/ original.ext
  proxy/ preview.mp4
  evidence/ scenes.json, frames/, transcript.json
  analysis/ batches/, analysis.json
  revisions/{revision-guid}/
    script.json, storyboard.json
    narration/ {segment-content-hash}.wav
    timeline.json, captions.srt, captions.ass
    preview/, render/, qc.json, generation-report.json
  manifests/ checkpoints.json
  temp/{job-guid}/
```

Files use generated IDs, not untrusted titles or original basenames for internal paths. Preserve original filename only as display metadata. Atomic writes use temp + flush + rename on same volume; check artifact existence/hash before marking completed. Reconcile DB and disk after crash. Exports outside workspace require explicit selected destination; do not overwrite without consent. Delete project only within validated workspace root, after confirmation; never delete linked originals. Detect junctions/symlinks/reparse points. Avoid automatic deleting completed exports; cleanup temporary files and unreferenced cache with preview.

## Persistence model

All IDs GUID or stable content-derived identifiers scoped to project. UTC timestamps. SQLite foreign keys/indexes and EF migrations; use WAL where appropriate, one writer/short transactions, per-operation DbContext via factory, backup DB before destructive migration, no large BLOBs.

| Entity | Important fields / indexes |
|---|---|
| Project | Id, Name, WorkspaceRelativePath, SourceId, ActiveRevisionId, CreatedUtc, UpdatedUtc, State; index UpdatedUtc |
| MediaAsset | Id, ProjectId, RelativePath or explicitly linked path, SHA256, DurationMs, Width, Height, Rotation, FrameRate rational, HasAudio, SizeBytes, Streams metadata; index ProjectId/SHA256 |
| Scene | Id, AssetId, StartMs, EndMs, FrameManifestPath, DetectorVersion; unique AssetId/StartMs |
| Transcript | Id, AssetId, Language, ModelVersion, ArtifactPath, Hash; words/segments stored JSON sidecar |
| Analysis | Id, AssetId, CacheKey, Provider, Model, PromptVersion, SchemaVersion, ArtifactPath, Hash, CreatedUtc; unique CacheKey |
| Revision | Id, ProjectId, ParentId nullable, OptionsJson, ScriptPath, StoryboardPath, TimelinePath, Version, CreatedUtc |
| NarrationSegment | Id, RevisionId, StableSegmentKey, TextHash, VoiceConfigHash, AudioPath, DurationSamples, SampleRate, CacheKey; unique RevisionId/StableSegmentKey |
| TimelineClip | Id, RevisionId, SegmentId, SourceSceneId, SourceStartMs/EndMs, OutputStartFrame, OutputFrameCount, CropConfigJson; index RevisionId/OutputStartFrame |
| GenerationJob | Id, ProjectId, RevisionId, OptionsSnapshot, Status, Stage, Attempt, ErrorCode, UpdatedUtc, CancellationRequested; index Status/CreatedUtc |
| StageCheckpoint | JobId, Stage, InputHash, OutputManifestPath, ArtifactHash, Status, CompletedUtc; unique JobId/Stage/InputHash |
| UsageRecord | Id, JobId, Stage, Provider, Model, BillingProfileId, RequestId, Attempt, RequestedUtc, UsageJson, PriceSnapshotId, ReservedUsd, EstimatedActualUsd nullable, Outcome, IsUnknown; indexes Provider/RequestedUtc, JobId |
| RenderOutput | Id, RevisionId, Profile, RelativePath, Hash, Size, DurationMs, QcStatus, CreatedUtc |
| Template/ChannelProfile | Id, Name, SettingsJson, Version, CreatedUtc; Phase 2 richer UI |
| AppSettings | Versioned non-secret settings; separate credential reference IDs |

Use JSON sidecars for large structured manifests and actual timestamp words; DB indices support project list, queue, revisions and cost queries. Define canonical source-of-truth for each: DB owns status and references; immutable versioned artifact owns detailed media/timeline data. Never maintain two independently editable timelines. Save new revision for edits; update index transactionally after artifact validation.

## Job execution and recovery

State machine: Queued → Running → Completed; Running → Pausing → Paused; Running → Cancelling → Cancelled; Running → Failed/NeedsReview/Blocked; Blocked/Paused/Failed/Cancelled → Queued only after explicit retry/resume and validation. Completed is immutable; new revision for regeneration. Stage statuses Pending/Running/Complete/Invalidated/Failed. Single active worker initially via bounded `Channel` or DB polling; persist queue before enqueue and atomically claim DB row; application-wide mutex or lease prevents duplicate app/CLI processing of same workspace. UI close prompts cancel/pause/continue while app stays open; no promise of processing after process exits. On restart stale Running → Paused/Interrupted, reconcile checkpoint and usage journal.

Stages: Inspect → Evidence → Transcribe → Analyze → Script → TTS → Timeline → Captions → Render → QC → Export. Each stage writes artifact manifest (hash, size, schema, input hash, dependency versions). For no audio, Transcribe succeeds with empty evidence. A failed cloud call does not invalidate prior successful stages. Pause between safe boundaries; cancellation interrupts active work, preserves committed chunks, removes only own incomplete temp files. Expose stage-level progress; indeterminate for unknown latency, actual percentage for frame/time progress only. Queue and cache do not require Redis or server.

## Invalidation rules

| Change | Invalidate / preserve |
|---|---|
| Source file hash / detector or sampling version | Evidence and all dependent analysis/script/timeline/render; do not trust old source IDs |
| Whisper model/language | Transcript and dependent analysis/script; unrelated visual-only evidence may remain |
| Analysis provider/model/prompt | Analysis and dependent work; evidence stays |
| Target duration / script style | Script onward; reuse analysis |
| One narration segment | Synthesis for that text/config only, then timeline/captions/render; other audio hashes retained |
| Voice / voice style / language | Affected TTS onward; language change may require script regeneration |
| Clip trim/replace / crop | Timeline and rendering; preserve valid narration; realign captions only if output offsets change |
| Font/color/theme | Subtitle styling and render only; retain alignment |
| Encoder/music/output size | Render/QC, plus timeline if aspect crop plan changes; retain analysis/TTS |

Cache key = SHA256 of canonical JSON with stage version, schema version, source hash, referenced artifact hashes, relevant settings, exact model/provider/prompt revision and voice options. Include billing/consent isolation if necessary for sensitive data. Use invariant ordering and encoding; no timestamps/random IDs unless actual semantic input. Cache only validated success, check file hash; no false cache hits. Cache local results, not provider paid caching by default.

## Native dependency strategy

Detect trusted configured executable path, then bundled trusted tool directory; avoid untrusted working-directory PATH. Check version, architecture, filters, encoders, actual 1-second encode. On unsupported NVENC driver or failure, fall back once to CPU with warning. No GPU promise based solely on listing an encoder. Whisper CPU baseline; optionally compatible CUDA runtime selected after real inference probe. Limit GPU concurrency to one heavy job by default. For native downloads show source URL, expected SHA256 and size, obtain user consent, verify and unpack safely. LibVLCSharp WPF airspace overlays tested; do not assume arbitrary transforms work. Review redistribution and model/font/music licenses before bundling.
