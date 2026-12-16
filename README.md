# Narravo Studio

Narravo Studio is a local-first Windows desktop app for turning authorized footage into narrated Reels and recaps. It uses WPF on .NET 9. FFmpeg processes the media locally, Whisper transcribes and aligns speech on the CPU, Gemini analyzes sampled footage, and Gemini TTS narrates. Gemini writes the script by default. OpenAI writing is available under the paid policy.

| Profile | Output | Targets |
|---|---|---|
| Reel | 1080 × 1920 | 30, 60, 90, or 180 seconds |
| Recap | 1920 × 1080 | 5 or 10 minutes |
| Low-resolution preview | 540 × 960 or 960 × 540 | Same options and cuts |

Phase 1 acceptance and verification evidence are tracked in [PROGRESS.md](docs/PROGRESS.md). The two-phase roadmap is in [DEVELOPMENT_PLAN.md](docs/DEVELOPMENT_PLAN.md).

## Build and launch

Use Windows 11 x64 and the .NET SDK version pinned in `global.json`. Install a trusted FFmpeg/FFprobe build with libass, AAC, and libx264. Use absolute paths in Settings or put the executables on your trusted PATH. A verified multilingual GGML Whisper model is needed for real generation. Narration supports English and Tagalog; source speech is transcribed locally with automatic language detection. Run `pwsh ./scripts/Install-CapCutCli.ps1` once to install the SHA-256-pinned Windows x64 release of capcut-cli with its bundled Node runtime. If you extracted it yourself, select its folder with **CapCut CLI…** in Settings and save. [capcut-cli v0.39.1 release](https://github.com/renezander030/capcut-cli/releases/tag/v0.39.1) · [MIT license](https://github.com/renezander030/capcut-cli/blob/v0.39.1/LICENSE)

```powershell
dotnet restore NarravoStudio.sln --locked-mode
dotnet build NarravoStudio.sln -c Release --no-restore
dotnet test NarravoStudio.sln -c Release --no-build
dotnet run --project src/NarravoStudio.Desktop -c Release --no-build
```

LibVLC and Whisper CPU runtime binaries are supplied by the NuGet dependencies. FFmpeg and the Whisper weights are external. Settings, the SQLite database, and keys protected with Windows DPAPI are stored under `%LOCALAPPDATA%/NarravoStudio`. Project media goes under `NarravoStudio` in your Windows Videos folder. Set the `NARRAVO_DATA` and `NARRAVO_WORKSPACE` environment variables to absolute paths to use different locations. Point the CLI and Desktop at the same pair of directories to share projects, settings, and credentials.

## Generate and export

To translate a complete video, open **Translate**, choose or change the source, select the target language and voice vibe, then choose **Translate video → CapCut**. Narravo transcribes speech locally, translates the text through the selected writing provider, and creates an editable CapCut project that keeps the full picture while replacing the original audio with translated voice and captions. Recap creation remains available inside **Create a summarized recap instead**.

1. Open **Settings** and configure FFmpeg, FFprobe, a checksum-verified Whisper model, and the exact Gemini model IDs. Run **Doctor**. Configure the billing profile and save its API key before verifying the profile. See [Phase 1 setup](docs/PHASE_1_SETUP.md) for the settings fields and free-tier and paid policy.
2. Import footage you have permission to use; the workspace keeps its own copy. For a recap, expand **Create a summarized recap instead** and choose format, duration, narration style, captions, and optional local music. **Source** loads playback, and **Play / Pause** controls it.
3. For a recap, review the cloud data and billing disclosure, then choose **Generate recap**. Use **Jobs** to pause, cancel, or resume. Source evidence, validated analysis, and successful narration chunks can be reused.
4. Open a completed result to edit the storyboard or caption text. Use **Regenerate selected speech** to synthesize one rewritten narration beat. **Build revision** saves the changes as a separate queue item and reuses the other narration assets.
5. Choose **Export CapCut…** to create a project folder. It contains the editable cuts, separate narration and music tracks, editable captions, the original video and audio files, and the caption, script, timeline, and quality sidecars.
6. Close CapCut, choose **Install in CapCut…** in Narravo’s Queue, and select the exported folder. Narravo copies and registers the draft in CapCut’s local project store and updates the media paths for that location. Reopen CapCut and select the project in Home. If you move the exported folder, installing it handles the move automatically. Use **Relink CapCut media…** to repair the original package in place. Keep the package folder and its `assets` folder together. The optional `capCutDrafts` setting points at a custom CapCut local project store.

CapCut uses editable, wrapped caption blocks sized to the canvas and safe area. **Highlight aligned words** groups aligned words into phrases for CapCut and writes the word timing into the ASS sidecar when the transcript match is at least 92%. The selected beat's cached voice can be previewed locally without another provider call.

Select **Automatic length** to let Narravo estimate a target from the unique scenes linked to confident analysis events. It reserves some footage for editing, then chooses a 15-second step within the selected format's supported range. The chosen length appears in the job after analysis. Choose **Lively** for upbeat, expressive narration, or select **English** or **Tagalog** as the narration language.

Local playback and offline fixtures require no API key. Generation sends sampled images, transcript excerpts, and narration to the selected provider as soon as a configured credential is available. Narravo does not enforce cloud-consent prompts, provider quota ceilings, or spending caps. Provider account limits and charges apply; usage/cost shown in the app is informational. Google may use free-tier content under its terms. [Gemini pricing](https://ai.google.dev/gemini-api/docs/pricing) · [Gemini terms](https://ai.google.dev/gemini-api/terms) · [OpenAI pricing](https://developers.openai.com/api/docs/pricing)

The **Usage** view reports local known spend and unresolved reservations, exports the journal to CSV, and shows cache storage. Its prune action removes only analysis/script cache folders older than 60 days after confirmation; future jobs may need new provider requests. Source video, evidence, generated narration, and finished CapCut projects are preserved.

In **Queue**, select a generated job and add a 9:16 or 16:9 variant when the source is long enough. Queued jobs can be moved up or down before dispatch; Pause stops the active job at a safe checkpoint and preserves verified work. New variants use the same source analysis cache and wait for the single local worker. Resume can replay a request whose prior provider outcome was unknown.

In **Projects**, select multiple rows and choose **Generate selected batch** to generate sequentially with the current Studio settings. Each job may send its evidence and narration to configured providers without an in-app consent prompt or local quota/spending cap. Matching queued or running jobs are skipped.

The Studio inspector supports local channel presets and project-specific preferences for output format, duration, narration, captions, and music. CapCut text uses the system font with the selected color and safe area. The ASS sidecar includes the selected font and applicable word timing. The local music library stores file references and rights notes under `%LOCALAPPDATA%/NarravoStudio/music-library.json`. Presets are saved in `%LOCALAPPDATA%/NarravoStudio/channel-profiles.json`.

Portrait drafts set an editable fit or crop transform on each source cut. In the storyboard, enable **Smart crop** and set X/Y (0–1) to choose the framing for that cut.

The CapCut workflow was validated on CapCut Desktop for Windows 9.8.0.4213. Narravo uses the format markers from a locally saved CapCut project when available. Create and save a local project once after a fresh CapCut installation to supply those markers.

Pinned native image processing and model licensing are listed in [Phase 2 dependency notes](docs/DEPENDENCIES_PHASE_2.md).

## Windows portable build

For a local self-contained x64 publish, run `pwsh ./scripts/Publish-Portable.ps1`. Choose a new or empty output directory. The folder includes an SPDX 2.3 package inventory, third-party notice summary, and `SHA256SUMS.txt`. FFmpeg and Whisper weights are not bundled; configure them in Settings. The publish is unsigned and has only been smoke-launched on the development machine. `pwsh ./scripts/Test-PortableLaunch.ps1 -PublishDirectory ./artifacts/portable` runs a local WPF and SQLite smoke check with an isolated profile. Keep `%LOCALAPPDATA%/NarravoStudio` and the Videos workspace when replacing the app folder; the portable bundle does not install, migrate, or uninstall user data.

An optional per-user installer can be built from the portable folder with `pwsh ./scripts/Build-Installer.ps1 -Portable ./artifacts/portable`. It requires Inno Setup 6; it preserves `%LOCALAPPDATA%/NarravoStudio` on uninstall and is unsigned unless an owner-authorized signing certificate is configured. `pwsh ./scripts/Invoke-Phase2ReleaseGate.ps1` runs locked restore, Release build, tests, WPF startup, portable publish and launch, and produces a manifest. Add `-BuildInstaller` and/or `-RunLongLocalBenchmark` when those local prerequisites are available. The benchmark uses synthetic media and reports the actual hardware rather than assuming an RTX 3050.

## CLI

```powershell
dotnet run --project src/NarravoStudio.Cli -c Release --no-build -- doctor
dotnet run --project src/NarravoStudio.Cli -c Release --no-build -- generate --input .\owned.mp4 --profile reel --duration 60 --dry-run
dotnet run --project src/NarravoStudio.Cli -c Release --no-build -- generate --input .\owned.mp4 --profile reel --duration 60 --provider gemini --output .\artifacts\live-reel
dotnet run --project src/NarravoStudio.Cli -c Release --no-build -- resume --job YOUR-JOB-GUID
dotnet run --project src/NarravoStudio.Cli -c Release --no-build -- capcut-relink --folder .\artifacts\moved-reel
dotnet run --project src/NarravoStudio.Cli -c Release --no-build -- capcut-install --folder .\artifacts\moved-reel
```

Use `projects` to list project IDs and `--project YOUR-PROJECT-GUID` to generate a new output from previously imported footage. Use `usage` to inspect local reservations and outcomes. The CLI takes keys from the Desktop-configured credential store. `--fake-providers` explicitly enables offline test data and synthetic audio. See [Phase 1 setup](docs/PHASE_1_SETUP.md) for fixture commands and acceptance checks.

Use only media, music, and voices you have permission to use. Review the result for factual grounding, narration, caption timing, and visual relevance before sharing.
