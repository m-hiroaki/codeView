#!/bin/bash
# Run native GUI probe checks locally on macOS before committing.
set -euo pipefail
codeview_root="$(cd "$(dirname "$0")" && pwd)"
cd "$codeview_root"
if [[ "$(uname -s)" != Darwin ]]; then
    echo 'ERROR: Run this script on macOS.' >&2
    exit 1
fi

codeview_mode=quick
codeview_rounds=1
if [[ $# -eq 1 && "$1" == --full ]]; then
    codeview_mode=full
    codeview_rounds=3
elif [[ $# -eq 1 && "$1" == --reference-only ]]; then
    codeview_mode=reference
    codeview_rounds=1
elif [[ $# -ne 0 ]]; then
    echo 'Usage: ./test-gui-mac.sh [--full | --reference-only]' >&2
    exit 2
fi

command -v dotnet >/dev/null || { echo 'ERROR: Install the .NET SDK specified in global.json.' >&2; exit 1; }
command -v python3 >/dev/null || { echo 'ERROR: Python 3 is required for GUI validation scripts.' >&2; exit 1; }

codeview_commit="$(git rev-parse HEAD 2>/dev/null || echo local)"
codeview_out="$codeview_root/artifacts/gui-local/macos"
codeview_app_dir="$codeview_out/app"
codeview_app="$codeview_app_dir/codeView"

rm -rf "$codeview_out/reference-search" "$codeview_out/trail" "$codeview_out/readonly" \
    "$codeview_out/row-projection" "$codeview_out/row-projection-contextual"
mkdir -p "$codeview_out"

echo "[1/4] Building GUI probe app..."
dotnet restore codeView.slnx --locked-mode --disable-parallel \
    -p:PublishAot=false -p:CodeViewPerformanceProbe=false -m:1 -nr:false
dotnet build src/codeView/codeView.csproj -c Release --no-restore \
    -p:PublishAot=false -p:PublishTrimmed=false -p:CodeViewPerformanceProbe=true \
    --output "$codeview_app_dir" -m:1 -nr:false

# Enable disposable GUI probe mode (isolates settings under artifacts/gui-local).
export GITHUB_ACTIONS=true

echo "[2/4] Running reference-search & UI checks (rounds=$codeview_rounds)..."
CODEVIEW_CHROME_CAPTURE=1 python3 tools/check_reference_search.py \
    --app "$codeview_app" --output "$codeview_out/reference-search" \
    --commit "$codeview_commit" --rounds "$codeview_rounds"
python3 tools/check_reference_search.py \
    --app "$codeview_app" --output "$codeview_out/trail" \
    --commit "$codeview_commit" --trail --rounds 1

if [[ "$codeview_mode" != reference ]]; then
    echo "[3/4] Running native read-only GUI checks (rounds=$codeview_rounds)..."
    codeview_ro_inputs="$codeview_out/inputs-readonly"
    mkdir -p "$codeview_ro_inputs"
    python3 -c "from pathlib import Path; p=Path('$codeview_ro_inputs'); (p/'起動確認.cs').write_bytes('// GUI_STARTUP 日本語 😀\r\nclass StartupFixture\r\n{\r\n    // original content\r\n}\r\n'.encode('utf-8')); (p/'empty.cs').write_bytes(b''); (p/'boundary.cs').write_bytes((('日本語😀\tValue ' * 12) + '\r\n').encode('utf-8'))"
    python3 tools/check_native_readonly.py \
        --app "$codeview_app" \
        --inputs "$codeview_ro_inputs/起動確認.cs" "$codeview_ro_inputs/empty.cs" "$codeview_ro_inputs/boundary.cs" \
        --output "$codeview_out/readonly" --rounds "$codeview_rounds" \
        --commit "$codeview_commit" --os macos

    echo "[4/4] Running row-projection GUI checks (rounds=$codeview_rounds)..."
    codeview_row_inputs="$codeview_out/inputs-row"
    mkdir -p "$codeview_row_inputs"
    python3 -c "from pathlib import Path; p=Path('$codeview_row_inputs'); (p/'mixed.cs').write_bytes(('before\r\n// '+'x'*(1024*1024)+' LONG_MATCH\r\n'+''.join('line'+str(i)+' 日本語😀\r\n' for i in range(100))).encode('utf-8')); (p/'empty.cs').write_bytes(b''); (p/'unicode.cs').write_bytes((('a\u0301日本語😀\tValue\r\nempty\rplain\n'*50)+'// 色分け 日本語😀\r\n').encode('utf-8')); (p/'definition.cs').write_text('class LONG_MATCH {}\n', encoding='utf-8')"
    python3 tools/check_row_projection.py \
        --app "$codeview_app" \
        --inputs "$codeview_row_inputs/mixed.cs" "$codeview_row_inputs/empty.cs" "$codeview_row_inputs/unicode.cs" \
        --output "$codeview_out/row-projection" --rounds "$codeview_rounds" \
        --commit "$codeview_commit" --os macos
    if [[ "$codeview_mode" == full ]]; then
        python3 tools/check_row_projection.py \
            --app "$codeview_app" \
            --inputs "$codeview_row_inputs/mixed.cs" "$codeview_row_inputs/empty.cs" "$codeview_row_inputs/unicode.cs" \
            --output "$codeview_out/row-projection-contextual" --rounds "$codeview_rounds" \
            --commit "$codeview_commit" --os macos --contextual
    fi
fi

echo "GUI validation passed ($codeview_mode): $codeview_out"
