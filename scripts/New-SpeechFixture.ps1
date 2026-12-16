param(
    [Parameter(Mandatory)][string]$Ffmpeg,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
$path = [IO.Path]::GetFullPath($Output)
$directory = Split-Path -Parent $path
New-Item -ItemType Directory -Force $directory | Out-Null
$raw = Join-Path $directory ('sapi-' + [Guid]::NewGuid().ToString('N') + '.wav')
try {
    # Windows speech is used only for this offline test fixture. Production narration uses Gemini TTS.
    $stream = New-Object -ComObject SAPI.SpFileStream
    $stream.Open($raw, 3)
    try {
        $voice = New-Object -ComObject SAPI.SpVoice
        $voice.AudioOutputStream = $stream
        $voice.Speak('The red square appears. Then the blue square takes its place.') | Out-Null
    }
    finally { $stream.Close() }
    & $Ffmpeg -hide_banner -loglevel error -y -i $raw -ar 16000 -ac 1 -c:a pcm_s16le $path
    if ($LASTEXITCODE) { throw "Could not normalize speech fixture ($LASTEXITCODE)." }
    $path
}
finally {
    Remove-Item -LiteralPath $raw -Force -ErrorAction SilentlyContinue
}

