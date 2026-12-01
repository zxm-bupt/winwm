#!/usr/bin/env bash
# Runs the Core tests, then publishes the single-file Windows exe to dist/winwm.exe.
# Works on Linux/macOS (EnableWindowsTargeting) and on Windows (Git Bash).
set -euo pipefail
cd "$(dirname "$0")"

# VirtualDesktopAccessor.dll (github.com/Ciantic/VirtualDesktopAccessor) is embedded in the exe.
# It is not committed; fetch the pinned release and verify its checksum.
VDA_URL="https://github.com/Ciantic/VirtualDesktopAccessor/releases/download/2024-12-16-windows11/VirtualDesktopAccessor.dll"
VDA_SHA256="8740c572a1c000e3b87ffeb1e4c397eae9af3bd4a2abdc3bcffacab4493f8ff5"
VDA_PATH="src/WinWM.App/Native/VirtualDesktopAccessor.dll"

sha256() {
    if command -v sha256sum >/dev/null; then sha256sum "$1" | cut -d' ' -f1
    else shasum -a 256 "$1" | cut -d' ' -f1; fi
}

if [[ ! -f "$VDA_PATH" || "$(sha256 "$VDA_PATH")" != "$VDA_SHA256" ]]; then
    echo "Downloading VirtualDesktopAccessor.dll..."
    mkdir -p "$(dirname "$VDA_PATH")"
    curl -fsSL --connect-timeout 20 --max-time 120 --retry 3 -o "$VDA_PATH.tmp" "$VDA_URL"
    if [[ "$(sha256 "$VDA_PATH.tmp")" != "$VDA_SHA256" ]]; then
        rm -f "$VDA_PATH.tmp"
        echo "error: VirtualDesktopAccessor.dll checksum mismatch" >&2
        exit 1
    fi
    mv "$VDA_PATH.tmp" "$VDA_PATH"
fi

dotnet test tests/WinWM.Core.Tests -c Release --nologo
dotnet publish src/WinWM.App -c Release --nologo -o dist
rm -f dist/*.pdb
ls -lh dist/winwm.exe
