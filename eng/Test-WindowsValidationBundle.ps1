$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:AVALONIA_TELEMETRY_OPTOUT = '1'

$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
if ($session -ne 0 -or !$([Environment]::Is64BitOperatingSystem)) {
    throw 'Expected a Windows x64 runner in isolated SSH session 0.'
}

$leaf = $env:RETROIDE_ARTIFACT_LEAF
if ($leaf -notmatch '^retro-ide-linux-x64-[a-f0-9]{12}-[a-zA-Z0-9]{8}\.tar\.gz$' -or
    $env:RETROIDE_ARTIFACT_SHA256 -notmatch '^[a-f0-9]{64}$') {
    throw 'The bundle name or SHA-256 is missing or invalid.'
}

$temp = [IO.Path]::GetTempPath()
$archive = Join-Path $temp $leaf
$root = Join-Path $temp ('retro-ide-validation-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
try {
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $env:RETROIDE_ARTIFACT_SHA256) {
        throw 'The copied bundle does not match the Linux build digest.'
    }
    & tar.exe -xzf $archive -C $root
    if ($LASTEXITCODE) { throw 'Bundle extraction failed.' }
    Remove-Item -LiteralPath $archive

    $bin = Join-Path $root 'bin'
    $manifest = Get-Content -LiteralPath (Join-Path $root 'sha256.json') -Raw | ConvertFrom-Json
    $entries = @($manifest.PSObject.Properties)
    foreach ($entry in $entries) {
        $file = Join-Path $bin $entry.Name
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.Value) {
            throw "Runtime artifact digest mismatch: $($entry.Name)."
        }
    }
    Write-Output "Windows host $env:COMPUTERNAME, SSH session $session. Verified $($entries.Count) Linux-built runtime files and bundle SHA $env:RETROIDE_ARTIFACT_SHA256."

    foreach ($project in 'RetroIde.UnitTests', 'RetroIde.IntegrationTests') {
        & dotnet vstest (Join-Path $bin "$project.dll") "/TestAdapterPath:$bin" "/ResultsDirectory:$root"
        if ($LASTEXITCODE) { throw "Prebuilt managed tests failed: $project." }
    }
    & dotnet (Join-Path $bin 'RetroIde.NativeTests.dll') --remote-control
    if ($LASTEXITCODE) { throw 'Prebuilt Win32 RemoteControl failed.' }
    Write-Output 'Passed all prebuilt Windows x64 validation.'
} finally {
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive }
    Remove-Item -LiteralPath $root -Recurse -Force
}
