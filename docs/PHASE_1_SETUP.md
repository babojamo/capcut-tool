# Phase 1 setup and verification

## Settings and credentials

In Settings, set `ffmpeg`, `ffprobe`, and `whisperModel` to absolute file paths. The file pickers fill in these fields. `preferGpu` defaults to true and the app probes NVENC with an actual encode. CPU libx264 remains required. Configure footprint limits with `maxInputMinutes` and `maxInputBytes`.

Set `geminiProfile` to a local identifier for the provider project, then save. Select Gemini under API credentials and store its key. Repeat with `openAiProfile` and OpenAI only if using the optional adapter. Profile names identify billing contexts and resolve to the Desktop's DPAPI-protected credentials for the current Windows user.

Set `analysisModel`, `storyModel`, `ttsModel`, and `voice`. Gemini analysis uses GenerateContent with JPEG evidence and structured output. Gemini 3.8 TTS uses the v1beta Interactions API with verbatim narration, separate style metadata, and WAV output; older configured TTS models retain GenerateContent support. English narration works with supported Gemini TTS models; Tagalog requires a Gemini 3.8 Flash TTS model that supports Filipino. Whisper transcribes source audio automatically and recognizes Tagalog with its `tl` language code. Confirm model availability, speech format, language, and voice in the current reference and your account. Prices and model support can change. [Gemini GenerateContent](https://ai.google.dev/api/generate-content) · [Gemini speech generation](https://ai.google.dev/gemini-api/docs/speech-generation) · [Gemini pricing](https://ai.google.dev/gemini-api/docs/pricing) · [Whisper language codes](https://github.com/openai/whisper/blob/main/whisper/tokenizer.py#L98)

No quota or price entries are required for dispatch. Choose model IDs and configure the relevant provider credential. Narravo sends sampled evidence and narration when generation starts, without an app-side cloud-consent prompt, quota ceiling, or spending cap. The provider account may reject requests or charge according to its current billing and rate policies. The usage ledger records provider-reported meters; local cost estimates are informational. Check [Gemini pricing](https://ai.google.dev/gemini-api/docs/pricing), [Gemini rate limits](https://ai.google.dev/gemini-api/docs/rate-limits), and [OpenAI pricing](https://developers.openai.com/api/docs/pricing) before using a credential.

## Offline verification

```powershell
dotnet restore NarravoStudio.sln --locked-mode
dotnet build NarravoStudio.sln -c Release --no-restore
dotnet test NarravoStudio.sln -c Release --no-build
./scripts/Invoke-Phase1Fixture.ps1 -Ffmpeg C:\path\ffmpeg.exe -Ffprobe C:\path\ffprobe.exe -Long
./scripts/Invoke-Phase1Fixture.ps1 -Ffmpeg C:\path\ffmpeg.exe -Ffprobe C:\path\ffprobe.exe -ForceCpu
```

Choose `-Output` on an SSD with several GiB available for the long fixture. The fixture script creates its own local database and workspace and performs no cloud calls. It produces actual MP4s using synthetic audio, including a silent Unicode/VFR input and rotated media. Native LibVLC and Whisper tests are opt-in. To run them, use an authorized checksum-verified Whisper model and a generated speech fixture.

```powershell
./scripts/New-SpeechFixture.ps1 -Ffmpeg C:\path\ffmpeg.exe -Output .\artifacts\speech.wav
$env:NARRAVO_TEST_MP4 = (Resolve-Path .\artifacts\RUN\reel30\result.mp4).Path
$env:NARRAVO_TEST_WHISPER = 'C:\path\ggml-tiny.en.bin'
$env:NARRAVO_TEST_SPEECH = (Resolve-Path .\artifacts\speech.wav).Path
$env:NARRAVO_TEST_FFMPEG = 'C:\path\ffmpeg.exe'
$env:NARRAVO_TEST_FFPROBE = 'C:\path\ffprobe.exe'
dotnet test tests/NarravoStudio.WindowsTests -c Release --no-build
powershell.exe -NoProfile -File .\scripts\Test-DesktopLaunch.ps1 -DotnetRoot 'C:\Program Files\dotnet' -Data .\artifacts\ui\data -Workspace .\artifacts\ui\workspace
```

## Live acceptance

The operator provides two things before live dispatch.

1. An unbilled Gemini Developer API project verified in Google AI Studio. Enter the key directly into Narravo Studio's **Settings → API credentials** for the saved profile. Use the default Windows data directory, or provide the custom data and media workspace paths. Keep the key in the local DPAPI store.
2. The local path to footage you have rights to process. Generation automatically sends sampled frames, transcript excerpts, evidence summaries, and generated narration text to the configured provider. Review provider data-use terms and account billing/limits. [Gemini data-use terms](https://ai.google.dev/gemini-api/terms)

Run the 60-second Reel first, then reuse that project for the two recaps. Keep the job ID to resume a paused or blocked run.

Use a source with enough distinct footage for a 10-minute recap and documented usage rights. The first command imports the source and may incur provider charges. Use the printed project ID to reuse the same evidence and analysis for subsequent outputs.

```powershell
dotnet run --project src/NarravoStudio.Cli -c Release --no-build -- generate --input .\authorized-story.mp4 --profile reel --duration 60 --provider gemini --output .\artifacts\live-reel
dotnet run --project src/NarravoStudio.Cli -c Release --no-build -- generate --project PROJECT-GUID --profile recap --duration 300 --provider gemini --output .\artifacts\live-recap-5m
dotnet run --project src/NarravoStudio.Cli -c Release --no-build -- generate --project PROJECT-GUID --profile recap --duration 600 --provider gemini --output .\artifacts\live-recap-10m
```

For each live run, retain the QC report, usage records, stage timings, and actual MP4. Check captions and audio at the start, middle, and end and review the story and source relevance against [the testing rubric](TESTING_RELEASE.md#qc-rubric-and-acceptance). If the provider rejects a request for quota or billing reasons, retain the saved job ID and resume after resolving the provider-side issue. To use OpenAI, set the story provider and configure its credential; OpenAI billing may apply.

## Dependency notes

The repository targets .NET 9 and pins SDK 9.0.318 in `global.json`. Exact NuGet dependencies and transitive hashes are in `Directory.Packages.props` and each project's lock file. FFmpeg and Whisper weights are excluded from the repo and application binaries. Review component and codec terms before distributing binaries, including bundled native LibVLC and Whisper dependencies. [FFmpeg legal](https://ffmpeg.org/legal.html) · [Gyan releases](https://github.com/GyanD/codexffmpeg/releases) · [LibVLCSharp licensing](https://code.videolan.org/videolan/LibVLCSharp) · [Whisper.net](https://github.com/sandrohanea/whisper.net) · [Whisper.cpp model registry and license](https://huggingface.co/ggerganov/whisper.cpp)
