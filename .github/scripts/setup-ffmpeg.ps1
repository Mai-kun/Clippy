# Test tools only. Update the version and checksum together using Gyan's release
# at https://www.gyan.dev/ffmpeg/builds/ and its versioned GitHub mirror.
$ErrorActionPreference = 'Stop'
$version = '9.1'
$sha256 = 'b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd'
$name = "ffmpeg-$version-essentials_build"
$url = "https://github.com/GyanD/codexffmpeg/releases/download/$version/$name.zip"
$zip = Join-Path $env:RUNNER_TEMP "$name.zip"

# curl retries transient HTTP errors (including 503) and timeouts. Never retry
# checksum failures or run tools from a different installation on PATH.
curl.exe --fail --silent --show-error --location --proto '=https' `
    --retry 3 --retry-max-time 240 --connect-timeout 15 --max-time 120 --output $zip $url
if ($LASTEXITCODE -ne 0) { throw "Cannot download $url (curl exit $LASTEXITCODE)" }
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
if ($hash -ne $sha256) { throw "Unexpected SHA-256 for $name.zip ($hash, expected $sha256)" }
Write-Host "$name.zip SHA-256 $hash"

Expand-Archive -LiteralPath $zip -DestinationPath $env:RUNNER_TEMP
$bin = Join-Path $env:RUNNER_TEMP "$name/bin"
foreach ($tool in 'ffmpeg', 'ffprobe') {
    $exe = Join-Path $bin "$tool.exe"
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "$exe missing from $name.zip" }
    $output = & $exe -version
    if ($LASTEXITCODE -ne 0 -or $output[0] -notlike "$tool version $version-*") {
        throw "Expected $tool $version from $exe, got $($output[0])"
    }
    Write-Host $output[0]
}
Add-Content -LiteralPath $env:GITHUB_PATH -Value $bin -Encoding utf8
