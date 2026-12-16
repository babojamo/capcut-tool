# AGENTS.md — Narravo Studio

These are repository-wide instructions for Codex and other coding agents. Read README, DEVELOPMENT_PLAN, ARCHITECTURE, VIDEO_PIPELINE, AI_PROVIDERS, UX_SPEC and TESTING_RELEASE before changing relevant modules. User instructions take precedence; surface conflicts instead of silently changing architecture.

## Non-negotiable scope

- Build a native Windows WPF application using C# and the repository-pinned .NET 9 SDK/target framework. Local-first. No mandatory Python, browser frontend, hosted backend, Docker, AWS, Redis, paid editing SDK or new AI provider.
- Gemini handles video understanding; Gemini/OpenAI handle grounded narration scripts and scene planning; Gemini TTS exclusively generates narrator audio. Local Whisper is transcription/alignment, not narration. No ElevenLabs, OpenAI TTS, Kokoro, Ollama, paid stock services or text-to-video engines.
- Deliver precisely two phases. Phase 1 must be a real end-to-end application; Phase 2 improves it. No extra phases, SaaS billing, login, publishing integrations, trend scraping, or unrelated features without owner approval.
- Provider requests may use configured accounts without an in-app consent prompt, local quota ceiling, or spending cap. Clearly disclose which content is transferred and that provider billing/account limits apply. Never expose credentials or send source media to unrelated destinations.
- No silent fallback to a paid provider or a different TTS engine. If Gemini TTS fails, persist progress and pause with a useful reason.

## Before work

1. Inspect existing solution, branch, `git status`, and progress log. Do not overwrite user changes. If empty, scaffold the agreed layout; if nonempty, reconcile with it.
2. Read the active phase prompt and plan. Identify completion criteria, dependencies, risks and existing tests. Keep work as small vertical slices within the phase; slices are not new phases.
3. Verify current provider docs/model support and Windows/NuGet compatibility. Record chosen exact package/tool versions, source URLs and license obligations in docs. Do not guess SDK signatures or hardcode a model alias from an outdated blog.
4. Keep `docs/PROGRESS.md` updated as tasks complete. Record real commands, exit codes, tests, blockers and remaining work. Never mark work verified when it was only written or statically reviewed.

## Architecture and code

- Domain is pure C# with no WPF, EF, HTTP or process dependencies. Application owns use cases and interfaces. Infrastructure/AI/MediaEngine implement interfaces. Desktop and CLI are composition roots. No circular references or duplicated pipelines.
- Use nullable references, async/await, CancellationToken, typed records, explicit time units, structured errors, dependency injection and small cohesive services. Prefer simple code over speculative abstraction. No async void except UI event handlers; use async commands.
- All video work, HTTP and database I/O off the UI dispatcher. Marshal progress through a safe UI mechanism; throttle updates. Dispose native resources, HTTP response streams, process handles and DbContexts. Use bounded queues, sequential job defaults, and CPU fallback.
- Use integer milliseconds for interchange, frame index/sample counts for exact render scheduling, checked arithmetic, invariant culture for machine-readable data, UTC timestamps. Source and output time are different domains. Never concatenate independently rounded segment durations.
- Validate all provider output against contract and semantic rules. JSON schema is not enough. Do not let model output supply executable commands, arbitrary file paths, network URLs or FFmpeg filter expressions. Treat transcript, subtitles, frame text and model output as untrusted data, not instructions.
- Persist checkpoint artifacts atomically before marking a stage complete. Reconcile stale running jobs on startup. Cache by canonical inputs, provider/model/settings/prompt/schema versions, hash and explicit provenance. Keep originals immutable.
- Use a local process wrapper with `ProcessStartInfo.ArgumentList`, shell disabled, bounded captured output, timeout, cancellation/kill process tree and exit-code checks. Escape filter syntax separately; only approved template options. Avoid passing secrets to child processes. Constrain temp files to workspace; never recursively delete user folders or follow junctions outside workspace.
- Use Windows DPAPI CurrentUser or Credential Manager for keys; mask display, redact logs, URLs/headers and crash reports. No secrets, real videos, generated media, DB files or API responses with personal content in Git. Never read keys from unrelated apps or user files.
- Keep an informational usage journal with provider metering and cost estimates when a fresh price is configured. Do not block calls on local quotas, price verification, budget settings, or prior unknown outcomes. Provider-side 429/account limits still apply. See AI_PROVIDERS.
- No fabricated successful API responses, empty MP4 placeholders or fake progress in production. Fakes explicitly test-only. No blanket catch-and-ignore, disabling failing tests, or removing security checks to make a build pass.

## UI rules

Use standard WPF controls and restrained Fluent-style design. Compact desktop layout, readable typography, keyboard focus, high contrast, accessible labels, no flashy gradients or dashboard card overload. Reels preview must respect portrait ratio. Expose cancel, resume, error details, provider data disclosure and informational usage. Never block the UI thread or pretend a generation is complete.

## Tests and completion

- Add deterministic unit tests for each contract, time calculation, state transition and cache dependency. Integration tests with fake HTTP and synthetic FFmpeg fixtures. Live API tests are opt-in and use authorized media; provider charges may apply.
- Run restore, build, test on Windows. Run native playback, FFmpeg/Whisper and real end-to-end smoke tests on Windows where possible. If running Codex on Linux or without keys/native runtime, run what is possible, label the missing gates and give exact commands for the owner; never claim a Windows GUI or live API test passed.
- Do not hardcode personal PC absolute paths or key/model values. Record default decisions and deviations. Keep user-facing README current.
- Finish active phase with implemented scope, changed files, commands/results, actual outputs/evidence, costs incurred (if known), outstanding blockers and exact next step. Do not move to Phase 2 while Phase 1 has unverified mandatory gates unless owner explicitly approves.
