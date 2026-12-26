#!/bin/bash
# Set up a clean macOS environment for developing, testing, and publishing codeView.
# Compatible with macOS default bash 3.2, Apple Silicon (arm64), and Intel (x64).
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: ./setup-mac.sh [--check-only] [--skip-ide] [--skip-restore] [--help]

Options:
  --check-only    Inspect installed tools without installing or modifying files.
  --skip-ide      Skip Visual Studio Code and recommended extensions.
  --skip-restore  Skip dotnet tool restore and dotnet restore.
  --help, -h      Show this help message and exit.
EOF
}

codeview_check_only=0
codeview_skip_ide=0
codeview_skip_restore=0

for arg in "$@"; do
    case "$arg" in
        --check-only) codeview_check_only=1 ;;
        --skip-ide) codeview_skip_ide=1 ;;
        --skip-restore) codeview_skip_restore=1 ;;
        --help|-h)
            usage
            exit 0
            ;;
        *)
            usage >&2
            exit 2
            ;;
    esac
done

codeview_root="$(cd "$(dirname "$0")" && pwd)"
cd "$codeview_root"

if [[ "$(uname -s)" != Darwin ]]; then
    echo 'ERROR: Run this script on macOS.' >&2
    exit 1
fi

codeview_arch="$(uname -m)"
case "$codeview_arch" in
    arm64) codeview_default_brew_prefix=/opt/homebrew ;;
    x86_64) codeview_default_brew_prefix=/usr/local ;;
    *)
        echo "ERROR: Unsupported host architecture: $codeview_arch" >&2
        exit 2
        ;;
esac

# Use a temp directory for downloaded installer scripts and clean it up on exit.
codeview_tmp_dir="$(mktemp -d "${TMPDIR:-/tmp}/codeview-setup.XXXXXX")"
trap 'rm -rf "$codeview_tmp_dir"' EXIT

codeview_missing=0
codeview_homebrew_url="${CODEVIEW_HOMEBREW_INSTALL_URL:-https://raw.githubusercontent.com/Homebrew/install/HEAD/install.sh}"
codeview_dotnet_url="${CODEVIEW_DOTNET_INSTALL_URL:-https://dot.net/v1/dotnet-install.sh}"
codeview_dotnet_dir="${DOTNET_INSTALL_DIR:-$HOME/.dotnet}"

log_ok() { printf '  [OK]       %s\n' "$1"; }
log_miss() { printf '  [MISSING]  %s\n' "$1"; codeview_missing=1; }
log_opt() { printf '  [OPTIONAL] %s\n' "$1"; }
log_step() { printf '\n[%s] %s\n' "$1" "$2"; }

# Read sdk.version from global.json without invoking python3 (avoids Xcode CLT stub dialog).
read_required_sdk_version() {
    local file="$codeview_root/global.json"
    if [[ ! -f "$file" ]]; then
        echo 'ERROR: global.json not found.' >&2
        exit 1
    fi
    local version
    version="$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$file" | head -n 1)"
    if [[ -z "$version" ]]; then
        echo 'ERROR: Could not read sdk.version from global.json.' >&2
        exit 1
    fi
    printf '%s\n' "$version"
}

# Check whether an installed SDK version satisfies global.json (latestPatch, allowPrerelease=false).
sdk_version_satisfies() {
    local installed="$1"
    local required="$2"
    # Reject prerelease versions (contain '-').
    case "$installed" in *-*) return 1 ;; esac
    case "$required" in *-*) return 1 ;; esac

    local i_maj i_min i_pat r_maj r_min r_pat
    IFS='.' read -r i_maj i_min i_pat <<< "$installed"
    IFS='.' read -r r_maj r_min r_pat <<< "$required"

    # Must be strictly numeric triple.
    case "$i_maj:$i_min:$i_pat" in
        ''|*:|:*|*[^0-9:]*) return 1 ;;
    esac
    case "$r_maj:$r_min:$r_pat" in
        ''|*:|:*|*[^0-9:]*) return 1 ;;
    esac

    if [[ "$i_maj" -ne "$r_maj" || "$i_min" -ne "$r_min" ]]; then
        return 1
    fi
    # Feature band is patch / 100 (e.g., 403 -> band 4).
    if [[ $((i_pat / 100)) -ne $((r_pat / 100)) ]]; then
        return 1
    fi
    if [[ "$i_pat" -ge "$r_pat" ]]; then
        return 0
    fi
    return 1
}

# Find a real (non-stub) git binary with version >= 2.23.0.
git_version_ok() {
    local git_bin="$1"
    local out ver maj min
    out="$("$git_bin" --version 2>/dev/null || true)"
    ver="$(printf '%s\n' "$out" | sed -n 's/.*git version \([0-9][0-9]*\.[0-9][0-9]*\).*/\1/p' | head -n 1)"
    if [[ -z "$ver" ]]; then
        return 1
    fi
    IFS='.' read -r maj min <<< "$ver"
    if [[ "$maj" -gt 2 ]]; then
        return 0
    fi
    if [[ "$maj" -eq 2 && "$min" -ge 23 ]]; then
        return 0
    fi
    return 1
}

find_real_git() {
    local candidate
    if command -v git >/dev/null 2>&1; then
        candidate="$(command -v git)"
        # Skip Apple /usr/bin/git shim when CLT is not installed.
        if [[ "$candidate" != /usr/bin/git || "$codeview_clt_ok" -eq 1 ]]; then
            printf '%s\n' "$candidate"
            return 0
        fi
    fi
    for candidate in \
        "$codeview_default_brew_prefix/bin/git" \
        /opt/homebrew/bin/git \
        /usr/local/bin/git; do
        if [[ -x "$candidate" ]]; then
            printf '%s\n' "$candidate"
            return 0
        fi
    done
    return 1
}

find_brew() {
    if command -v brew >/dev/null 2>&1; then
        command -v brew
        return 0
    fi
    local candidate
    for candidate in "$codeview_default_brew_prefix/bin/brew" /opt/homebrew/bin/brew /usr/local/bin/brew; do
        if [[ -x "$candidate" ]]; then
            printf '%s\n' "$candidate"
            return 0
        fi
    done
    return 1
}

append_line_once() {
    local file="$1"
    local marker="$2"
    local block="$3"
    mkdir -p "$(dirname "$file")"
    touch "$file"
    if ! grep -Fq "$marker" "$file" 2>/dev/null; then
        printf '\n%s\n%s\n' "$marker" "$block" >> "$file"
    fi
}

has_required_dotnet_sdk() {
    local required="$1"
    if ! command -v dotnet >/dev/null 2>&1; then
        return 1
    fi
    local line ver
    while IFS= read -r line; do
        ver="$(printf '%s\n' "$line" | sed -n 's/^\([^[:space:]]*\)[[:space:]].*/\1/p')"
        if [[ -n "$ver" ]] && sdk_version_satisfies "$ver" "$required"; then
            printf '%s\n' "$ver"
            return 0
        fi
    done <<EOF
$(dotnet --list-sdks 2>/dev/null || true)
EOF
    return 1
}

find_code_cli() {
    if command -v code >/dev/null 2>&1; then
        command -v code
        return 0
    fi
    local app_cli="${CODEVIEW_VSCODE_APP_CLI:-/Applications/Visual Studio Code.app/Contents/Resources/app/bin/code}"
    if [[ -n "$app_cli" && -x "$app_cli" ]]; then
        printf '%s\n' "$app_cli"
        return 0
    fi
    return 1
}

read_recommended_extensions() {
    local ext_file="$codeview_root/.vscode/extensions.json"
    if [[ ! -f "$ext_file" ]]; then
        return 0
    fi
    if command -v python3 >/dev/null 2>&1 && { [[ "$codeview_clt_ok" -eq 1 ]] || [[ "$(command -v python3)" != /usr/bin/python3 ]]; }; then
        python3 - "$ext_file" <<'PY'
import json, sys
with open(sys.argv[1], encoding="utf-8") as f:
    data = json.load(f)
for ext in data.get("recommendations", []):
    if isinstance(ext, str) and ext.strip():
        print(ext.strip())
PY
    else
        # Fallback parser when python3 is unavailable (e.g. --check-only before CLT install).
        grep -Eo '"[A-Za-z0-9._-]+\.[A-Za-z0-9._-]+"' "$ext_file" | tr -d '"' || true
    fi
}

# Prepend default dotnet directories so installed SDK/tools are visible immediately.
if [[ -d "$codeview_dotnet_dir" ]]; then
    export DOTNET_ROOT="$codeview_dotnet_dir"
    export PATH="$codeview_dotnet_dir:$PATH"
fi
if [[ -d "$HOME/.dotnet/tools" ]]; then
    export PATH="$HOME/.dotnet/tools:$PATH"
fi

codeview_required_sdk="$(read_required_sdk_version)"

echo "=== codeView macOS Development Setup ($codeview_arch) ==="
echo "Repository: $codeview_root"
echo "Required .NET SDK (global.json latestPatch): $codeview_required_sdk"

# [1/8] Xcode Command Line Tools
log_step '1/8' 'Xcode Command Line Tools'
codeview_clt_ok=0
codeview_clt_path="$(xcode-select -p 2>/dev/null || true)"
if [[ -n "$codeview_clt_path" && -d "$codeview_clt_path" ]]; then
    codeview_clt_ok=1
    log_ok "Xcode CLT ($codeview_clt_path)"
else
    if [[ "$codeview_check_only" -eq 1 ]]; then
        log_miss 'Xcode Command Line Tools (run: xcode-select --install)'
    else
        echo '  Starting Xcode Command Line Tools installer...'
        xcode-select --install || true
        echo 'ERROR: Complete the Xcode Command Line Tools installation dialog, then re-run ./setup-mac.sh.' >&2
        exit 1
    fi
fi

# [2/8] Homebrew
log_step '2/8' 'Homebrew'
codeview_brew=''
if codeview_brew="$(find_brew)"; then
    eval "$("$codeview_brew" shellenv 2>/dev/null || true)"
    log_ok "Homebrew ($codeview_brew)"
else
    if [[ "$codeview_check_only" -eq 1 ]]; then
        log_miss 'Homebrew'
    else
        echo '  Installing Homebrew...'
        codeview_brew_installer="$codeview_tmp_dir/install-homebrew.sh"
        curl -fsSL "$codeview_homebrew_url" -o "$codeview_brew_installer"
        NONINTERACTIVE=1 /bin/bash "$codeview_brew_installer"
        codeview_brew="$(find_brew)" || { echo 'ERROR: Homebrew installation succeeded but brew was not found.' >&2; exit 1; }
        eval "$("$codeview_brew" shellenv)"
        append_line_once "$HOME/.zprofile" '# codeView Homebrew' "eval \"\$($codeview_brew shellenv)\""
        log_ok "Homebrew installed ($codeview_brew)"
    fi
fi

# [3/8] Git (>= 2.23.0)
log_step '3/8' 'Git (>= 2.23.0)'
codeview_git=''
if codeview_git="$(find_real_git)" && git_version_ok "$codeview_git"; then
    log_ok "$("$codeview_git" --version) ($codeview_git)"
else
    if [[ "$codeview_check_only" -eq 1 ]]; then
        if [[ -n "$codeview_git" ]]; then
            log_miss "Git >= 2.23.0 required (found: $("$codeview_git" --version 2>/dev/null || echo unknown))"
        else
            log_miss 'Git (>= 2.23.0)'
        fi
    else
        [[ -n "$codeview_brew" ]] || { echo 'ERROR: Homebrew is required to install Git.' >&2; exit 1; }
        echo '  Installing Git via Homebrew...'
        "$codeview_brew" install git
        codeview_git="$(find_real_git)"
        git_version_ok "$codeview_git" || { echo 'ERROR: Installed Git does not meet >= 2.23.0.' >&2; exit 1; }
        log_ok "$("$codeview_git" --version) ($codeview_git)"
    fi
fi

# [4/8] Python 3
log_step '4/8' 'Python 3'
codeview_python_ok=0
if command -v python3 >/dev/null 2>&1; then
    codeview_py_path="$(command -v python3)"
    if [[ "$codeview_py_path" != /usr/bin/python3 || "$codeview_clt_ok" -eq 1 ]]; then
        if "$codeview_py_path" --version >/dev/null 2>&1; then
            codeview_python_ok=1
            log_ok "$("$codeview_py_path" --version 2>&1) ($codeview_py_path)"
        fi
    fi
fi
if [[ "$codeview_python_ok" -eq 0 ]]; then
    if [[ "$codeview_check_only" -eq 1 ]]; then
        log_miss 'Python 3'
    else
        [[ -n "$codeview_brew" ]] || { echo 'ERROR: Homebrew is required to install Python 3.' >&2; exit 1; }
        echo '  Installing python@3.12 via Homebrew...'
        "$codeview_brew" install python@3.12
        log_ok "$(python3 --version 2>&1)"
    fi
fi

# [5/8] .NET SDK (global.json latestPatch)
log_step '5/8' ".NET SDK ($codeview_required_sdk, latestPatch)"
codeview_sdk_found=''
if codeview_sdk_found="$(has_required_dotnet_sdk "$codeview_required_sdk")"; then
    log_ok ".NET SDK $codeview_sdk_found"
else
    if [[ "$codeview_check_only" -eq 1 ]]; then
        log_miss ".NET SDK $codeview_required_sdk (latestPatch, non-prerelease)"
    else
        echo "  Installing .NET SDK $codeview_required_sdk into $codeview_dotnet_dir..."
        codeview_dotnet_installer="$codeview_tmp_dir/dotnet-install.sh"
        curl -fsSL "$codeview_dotnet_url" -o "$codeview_dotnet_installer"
        /bin/bash "$codeview_dotnet_installer" --version "$codeview_required_sdk" --install-dir "$codeview_dotnet_dir"
        export DOTNET_ROOT="$codeview_dotnet_dir"
        export PATH="$codeview_dotnet_dir:$HOME/.dotnet/tools:$PATH"
        append_line_once "$HOME/.zshrc" '# codeView .NET SDK' "export DOTNET_ROOT=\"$codeview_dotnet_dir\"
export PATH=\"\$DOTNET_ROOT:\$HOME/.dotnet/tools:\$PATH\""
        codeview_sdk_found="$(has_required_dotnet_sdk "$codeview_required_sdk")" || {
            echo "ERROR: .NET SDK $codeview_required_sdk was not found after installation." >&2
            exit 1
        }
        log_ok ".NET SDK $codeview_sdk_found installed ($codeview_dotnet_dir)"
    fi
fi

# [6/8] .NET global tool: dotnet-coverage
log_step '6/8' 'dotnet-coverage (GUI coverage)'
if command -v dotnet-coverage >/dev/null 2>&1; then
    log_ok "dotnet-coverage ($(command -v dotnet-coverage))"
else
    if [[ "$codeview_check_only" -eq 1 ]]; then
        log_miss 'dotnet-coverage (run: dotnet tool install --global dotnet-coverage)'
    else
        echo '  Installing dotnet-coverage globally...'
        dotnet tool install --global dotnet-coverage
        export PATH="$HOME/.dotnet/tools:$PATH"
        log_ok 'dotnet-coverage installed'
    fi
fi

# [7/8] Visual Studio Code (+ recommended extensions) & GitHub CLI (optional)
log_step '7/8' 'IDE and CLI tools (VS Code, extensions, gh)'
if [[ "$codeview_skip_ide" -eq 1 ]]; then
    log_opt 'VS Code skipped (--skip-ide)'
else
    codeview_code_cli=''
    if codeview_code_cli="$(find_code_cli)"; then
        log_ok "VS Code ($codeview_code_cli)"
    else
        if [[ "$codeview_check_only" -eq 1 ]]; then
            log_miss 'Visual Studio Code'
        else
            [[ -n "$codeview_brew" ]] || { echo 'ERROR: Homebrew is required to install VS Code.' >&2; exit 1; }
            echo '  Installing Visual Studio Code via Homebrew...'
            "$codeview_brew" install --cask visual-studio-code
            codeview_code_cli="$(find_code_cli)" || {
                echo 'ERROR: VS Code installed but code CLI was not found.' >&2
                exit 1
            }
            log_ok "VS Code installed ($codeview_code_cli)"
        fi
    fi

    if [[ -n "$codeview_code_cli" ]]; then
        codeview_installed_exts="$("$codeview_code_cli" --list-extensions 2>/dev/null || true)"
        while IFS= read -r ext; do
            [[ -n "$ext" ]] || continue
            if printf '%s\n' "$codeview_installed_exts" | grep -Fxqi "$ext"; then
                log_ok "VS Code extension: $ext"
            else
                if [[ "$codeview_check_only" -eq 1 ]]; then
                    log_miss "VS Code extension: $ext"
                else
                    echo "  Installing VS Code extension: $ext"
                    "$codeview_code_cli" --install-extension "$ext"
                    log_ok "VS Code extension installed: $ext"
                fi
            fi
        done <<EOF
$(read_recommended_extensions)
EOF
    fi
fi

if command -v gh >/dev/null 2>&1; then
    log_ok "GitHub CLI ($(command -v gh))"
else
    if [[ "$codeview_check_only" -eq 1 ]]; then
        log_opt 'GitHub CLI (gh) not installed (optional for PR/Issue workflows)'
    else
        [[ -n "$codeview_brew" ]] || { echo 'ERROR: Homebrew is required to install gh.' >&2; exit 1; }
        echo '  Installing GitHub CLI (gh) via Homebrew...'
        "$codeview_brew" install gh
        log_ok "GitHub CLI installed ($(command -v gh))"
    fi
fi

# [8/8] Restore repository tools and NuGet packages
log_step '8/8' 'Repository restore (.config/dotnet-tools.json & codeView.slnx)'
if [[ "$codeview_skip_restore" -eq 1 ]]; then
    log_opt 'Restore skipped (--skip-restore)'
elif [[ "$codeview_check_only" -eq 1 ]]; then
    log_opt 'Restore skipped (--check-only)'
else
    dotnet tool restore --tool-manifest "$codeview_root/.config/dotnet-tools.json"
    dotnet restore "$codeview_root/codeView.slnx" --locked-mode --disable-parallel \
        -p:PublishAot=false -p:CodeViewPerformanceProbe=false -m:1 -nr:false
    log_ok 'Repository tools and packages restored'
fi

echo ''
if [[ "$codeview_check_only" -eq 1 ]]; then
    if [[ "$codeview_missing" -ne 0 ]]; then
        echo 'RESULT: Missing required tools detected. Run ./setup-mac.sh to install them.' >&2
        exit 1
    fi
    echo 'RESULT: All required macOS development tools are installed.'
    exit 0
fi

cat <<'EOF'
=== Setup complete ===
If this is a new installation, open a new terminal (or run `source ~/.zshrc`) to pick up PATH updates.

Next steps:
  ./test-mac.sh              # Unit tests + Python tools tests (auto-publishes app if missing)
  ./test-gui-mac.sh          # Native GUI validation checks
  ./build-mac.sh             # Native AOT .app publish
EOF
