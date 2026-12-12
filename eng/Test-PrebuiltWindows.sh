#!/usr/bin/env bash
set -euo pipefail

if (( $# > 1 )); then
    printf 'Usage: %s [ssh-host]\n' "$0" >&2
    exit 2
fi
host=${1:-LEGION2}
if [[ ! $host =~ ^[A-Za-z0-9][A-Za-z0-9.-]*$ ]]; then
    printf 'Supply an SSH host alias or hostname.\n' >&2
    exit 2
fi
cd -- "$(dirname -- "$0")/.."
scratch=$(mktemp -d "${TMPDIR:-/tmp}/retroide-win-validation.XXXXXXXX")
trap 'rm -rf -- "$scratch"' EXIT

projects=(RetroIde.UnitTests RetroIde.IntegrationTests RetroIde.NativeTests)
for project in "${projects[@]}"; do
    dotnet build "tests/$project/$project.csproj" -c Release --disable-build-servers \
        -r win-x64 --self-contained false --artifacts-path "$scratch/build" \
        -p:DebugType=None -p:DebugSymbols=false
done

archive=$scratch/windows-runtime.tar.gz
python3 - "$scratch/build" "$archive" "${projects[@]}" <<'PY'
from hashlib import sha256
from io import BytesIO
import json
from pathlib import Path
import sys
import tarfile

root, archive = map(Path, sys.argv[1:3])
files = {}
for project in sys.argv[3:]:
    directory = root / "bin" / project / "release_win-x64"
    dependency_manifest = json.loads((directory / (project + ".deps.json")).read_text())
    if not dependency_manifest["runtimeTarget"]["name"].endswith("/win-x64"):
        raise SystemExit(f"{project} did not build for win-x64.")
    for file in directory.rglob("*"):
        if not file.is_file() or file.suffix.lower() not in {".dll", ".exe", ".json"}:
            continue
        name = file.relative_to(directory).as_posix()
        digest = sha256(file.read_bytes()).hexdigest()
        if name in files and files[name][1] != digest:
            raise SystemExit(f"Conflicting runtime files at {name}.")
        files[name] = (file, digest)

with tarfile.open(archive, "w:gz") as output:
    manifest = json.dumps({name: files[name][1] for name in sorted(files)}).encode()
    entry = tarfile.TarInfo("sha256.json")
    entry.size = len(manifest)
    output.addfile(entry, BytesIO(manifest))
    for name, (file, _) in sorted(files.items()):
        output.add(file, arcname="bin/" + name)
print(f"Packed {len(files)} runtime files in {archive.stat().st_size:,} bytes.")
PY

digest=$(sha256sum "$archive" | cut -d' ' -f1)
leaf="retro-ide-linux-x64-${digest:0:12}-${scratch##*.}.tar.gz"
ssh_options=(-o BatchMode=yes -o ConnectTimeout=5 -o StrictHostKeyChecking=yes -o ClearAllForwardings=yes)
encode() { iconv -f UTF-8 -t UTF-16LE | base64 -w0; }
temp_query=$(printf '%s' '[Console]::WriteLine([IO.Path]::GetTempPath())' | encode)
remote_temp=$(timeout 20s ssh "${ssh_options[@]}" "$host" "powershell.exe -NoProfile -NonInteractive -EncodedCommand $temp_query" | tr -d '\r' | sed 's@\\@/@g')
[[ "$remote_temp" =~ ^[A-Za-z]:/ && "$remote_temp" != *$'\n'* ]]
timeout 150s scp -q "${ssh_options[@]}" "$archive" "$host:${remote_temp%/}/$leaf"

command=$(
    printf '$env:RETROIDE_ARTIFACT_LEAF="%s"\n$env:RETROIDE_ARTIFACT_SHA256="%s"\n' "$leaf" "$digest"
    cat eng/Test-WindowsValidationBundle.ps1
)
runner=$(printf '%s\n' "$command" | encode)
timeout 180s ssh "${ssh_options[@]}" "$host" "powershell.exe -NoProfile -NonInteractive -EncodedCommand $runner"
