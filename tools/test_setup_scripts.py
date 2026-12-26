"""Unit tests for macOS and Windows developer environment setup scripts (offline fakes)."""
from __future__ import annotations

import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]


@unittest.skipIf(os.name == "nt", "macOS shell setup tests require POSIX")
class MacSetupScriptTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory(prefix="codeView setup ! ")
        self.addCleanup(self.tmp.cleanup)
        self.base = Path(self.tmp.name)
        self.repo = self.base / "repo"
        self.repo.mkdir()
        self.home = self.base / "home"
        self.home.mkdir()
        self.bin = self.base / "fake-bin"
        self.bin.mkdir()
        self.clt = self.base / "clt"
        self.clt.mkdir()
        self.log = self.base / "calls.jsonl"
        self.installers = self.base / "installers"
        self.installers.mkdir()

        shutil.copy2(ROOT / "setup-mac.sh", self.repo / "setup-mac.sh")
        (self.repo / "setup-mac.sh").chmod(0o755)
        (self.repo / "global.json").write_text(
            json.dumps({"sdk": {"version": "10.0.403", "rollForward": "latestPatch", "allowPrerelease": False}}),
            encoding="utf-8",
        )
        (self.repo / ".vscode").mkdir()
        (self.repo / ".vscode" / "extensions.json").write_text(
            json.dumps({"recommendations": ["ms-dotnettools.csharp"]}),
            encoding="utf-8",
        )
        (self.repo / ".config").mkdir()
        (self.repo / ".config" / "dotnet-tools.json").write_text(
            json.dumps({"version": 1, "isRoot": True, "tools": {}}),
            encoding="utf-8",
        )
        (self.repo / "codeView.slnx").write_text("<Solution />\n", encoding="utf-8")

        # Fake installer scripts (served via file:// URLs or fake curl)
        self.dotnet_installer = self.installers / "dotnet-install.sh"
        self.dotnet_installer.write_text(
            "#!/bin/bash\n"
            "echo \"dotnet-install $*\" >> \"$TEST_LOG\"\n"
            "install_dir=\"\"\n"
            "ver=\"\"\n"
            "while [ $# -gt 0 ]; do\n"
            "  case \"$1\" in\n"
            "    --install-dir) install_dir=\"$2\"; shift 2 ;;\n"
            "    --version) ver=\"$2\"; shift 2 ;;\n"
            "    *) shift ;;\n"
            "  esac\n"
            "done\n"
            "mkdir -p \"$install_dir\"\n"
            "cat > \"$install_dir/dotnet\" <<EOF\n"
            "#!/bin/sh\n"
            "echo \"dotnet \\$*\" >> \"\\$TEST_LOG\"\n"
            "if [ \"\\$1\" = \"--list-sdks\" ]; then echo \"$ver [$install_dir/sdk]\"; exit 0; fi\n"
            "if [ \"\\$1\" = \"tool\" ] && [ \"\\$2\" = \"install\" ]; then\n"
            "  mkdir -p \"\\$HOME/.dotnet/tools\"\n"
            "  printf '#!/bin/sh\\nexit 0\\n' > \"\\$HOME/.dotnet/tools/dotnet-coverage\"\n"
            "  chmod +x \"\\$HOME/.dotnet/tools/dotnet-coverage\"\n"
            "  exit 0\n"
            "fi\n"
            "if [ \"\\$1\" = \"restore\" ]; then exit \\${TEST_RESTORE_EXIT:-0}; fi\n"
            "exit 0\n"
            "EOF\n"
            "chmod +x \"$install_dir/dotnet\"\n",
            encoding="utf-8",
        )
        self.dotnet_installer.chmod(0o755)

        self.brew_installer = self.installers / "install-homebrew.sh"
        self.brew_installer.write_text(
            "#!/bin/bash\n"
            "echo \"homebrew-install\" >> \"$TEST_LOG\"\n",
            encoding="utf-8",
        )
        self.brew_installer.chmod(0o755)

        # Standard fake system binaries
        self._write_bin("uname", '#!/bin/sh\nif [ "$1" = "-s" ]; then echo "${TEST_OS:-Darwin}"; else echo "${TEST_ARCH:-arm64}"; fi\n')
        self._write_bin(
            "xcode-select",
            f'#!/bin/sh\n'
            f'if [ "$1" = "-p" ]; then\n'
            f'  if [ "${{TEST_NO_CLT:-0}}" = "1" ]; then exit 2; fi\n'
            f'  echo "{self.clt}"\n'
            f'  exit 0\n'
            f'fi\n'
            f'echo "xcode-select $*" >> "$TEST_LOG"\n'
            f'exit 0\n',
        )
        self._write_bin(
            "curl",
            '#!/bin/sh\n'
            'url=""\nout=""\n'
            'while [ $# -gt 0 ]; do\n'
            '  case "$1" in\n'
            '    -o) out="$2"; shift 2 ;;\n'
            '    http*|file*) url="$1"; shift ;;\n'
            '    *) shift ;;\n'
            '  esac\n'
            'done\n'
            'echo "curl $url" >> "$TEST_LOG"\n'
            'case "$url" in\n'
            '  file://*dotnet*) cp "$TEST_DOTNET_INSTALLER" "$out" ;;\n'
            '  file://*homebrew*) cp "$TEST_BREW_INSTALLER" "$out" ;;\n'
            '  *) echo "unexpected url: $url" >&2; exit 1 ;;\n'
            'esac\n',
        )
        # Keep basic POSIX tools available by appending minimal system path
        self.base_env = {
            "HOME": str(self.home),
            "TMPDIR": str(self.base),
            "PATH": f"{self.bin}:/usr/bin:/bin:/usr/sbin:/sbin",
            "TEST_LOG": str(self.log),
            "CODEVIEW_DOTNET_INSTALL_URL": self.dotnet_installer.as_uri(),
            "CODEVIEW_HOMEBREW_INSTALL_URL": self.brew_installer.as_uri(),
            "TEST_DOTNET_INSTALLER": str(self.dotnet_installer),
            "TEST_BREW_INSTALLER": str(self.brew_installer),
            "DOTNET_INSTALL_DIR": str(self.home / ".dotnet"),
            "CODEVIEW_VSCODE_APP_CLI": str(self.base / "no-vscode" / "code"),
        }

    def _write_bin(self, name: str, content: str) -> Path:
        path = self.bin / name
        path.write_text(content, encoding="utf-8")
        path.chmod(0o755)
        return path

    def _populate_all_tools(
        self,
        *,
        sdk_versions: list[str] | None = None,
        git_version: str = "2.45.0",
        extensions: list[str] | None = None,
        include_gh: bool = True,
        include_coverage: bool = True,
        include_python: bool = True,
    ) -> None:
        sdks = sdk_versions if sdk_versions is not None else ["10.0.403"]
        exts = extensions if extensions is not None else ["ms-dotnettools.csharp"]

        self._write_bin(
            "brew",
            '#!/bin/sh\n'
            'if [ "$1" = "shellenv" ]; then exit 0; fi\n'
            'echo "brew $*" >> "$TEST_LOG"\n'
            'exit 0\n',
        )
        self._write_bin("git", f'#!/bin/sh\nif [ "$1" = "--version" ]; then echo "git version {git_version}"; exit 0; fi\nexit 0\n')
        if include_python:
            self._write_bin("python3", '#!/bin/sh\nif [ "$1" = "--version" ]; then echo "Python 3.12.7"; exit 0; fi\nexit 0\n')
        sdk_out = "\\n".join(f"{v} [{self.home}/.dotnet/sdk]" for v in sdks)
        self._write_bin(
            "dotnet",
            '#!/bin/sh\n'
            'echo "dotnet $*" >> "$TEST_LOG"\n'
            f'if [ "$1" = "--list-sdks" ]; then printf "{sdk_out}\\n"; exit 0; fi\n'
            'if [ "$1" = "restore" ]; then exit ${TEST_RESTORE_EXIT:-0}; fi\n'
            'exit 0\n',
        )
        if include_coverage:
            self._write_bin("dotnet-coverage", '#!/bin/sh\nexit 0\n')
        ext_out = "\\n".join(exts)
        self._write_bin(
            "code",
            '#!/bin/sh\n'
            f'if [ "$1" = "--list-extensions" ]; then printf "{ext_out}\\n"; exit 0; fi\n'
            'echo "code $*" >> "$TEST_LOG"\n'
            'exit 0\n',
        )
        if include_gh:
            self._write_bin("gh", '#!/bin/sh\nexit 0\n')

    def _run_setup(self, *args: str, extra_env: dict[str, str] | None = None, cwd: Path | None = None) -> subprocess.CompletedProcess[str]:
        env = dict(self.base_env)
        if extra_env:
            env.update(extra_env)
        return subprocess.run(
            [str(self.repo / "setup-mac.sh"), *args],
            cwd=cwd or self.base,
            env=env,
            capture_output=True,
            text=True,
        )

    def _log_lines(self) -> list[str]:
        return self.log.read_text(encoding="utf-8").splitlines() if self.log.exists() else []

    def test_help_exits_zero(self) -> None:
        res = self._run_setup("--help")
        self.assertEqual(res.returncode, 0)
        self.assertIn("--check-only", res.stdout)

    def test_invalid_arg_exits_two(self) -> None:
        res = self._run_setup("--unknown-flag")
        self.assertEqual(res.returncode, 2)
        self.assertIn("Usage:", res.stderr)

    def test_non_macos_exits_one(self) -> None:
        res = self._run_setup(extra_env={"TEST_OS": "Linux"})
        self.assertEqual(res.returncode, 1)
        self.assertIn("macOS", res.stderr)

    def test_all_present_is_idempotent_and_skips_installers(self) -> None:
        self._populate_all_tools()
        res = self._run_setup()
        self.assertEqual(res.returncode, 0, res.stderr + res.stdout)
        logs = self._log_lines()
        self.assertFalse(any(line.startswith("curl ") for line in logs))
        self.assertFalse(any(line.startswith("brew install") for line in logs))
        self.assertFalse(any(line.startswith("code --install-extension") for line in logs))
        self.assertTrue(any(line.startswith("dotnet tool restore") for line in logs))
        self.assertTrue(any(line.startswith("dotnet restore") for line in logs))

    def test_check_only_passes_without_optional_gh(self) -> None:
        self._populate_all_tools(include_gh=False)
        res = self._run_setup("--check-only")
        self.assertEqual(res.returncode, 0, res.stderr + res.stdout)
        self.assertIn("[OPTIONAL]", res.stdout)
        self.assertEqual(self._log_lines(), ["dotnet --list-sdks"])

    def test_check_only_fails_when_required_tool_missing(self) -> None:
        self._populate_all_tools(include_coverage=False)
        res = self._run_setup("--check-only")
        self.assertEqual(res.returncode, 1)
        self.assertIn("[MISSING]  dotnet-coverage", res.stdout)

    def test_check_only_fails_without_xcode_clt(self) -> None:
        self._populate_all_tools()
        res = self._run_setup("--check-only", extra_env={"TEST_NO_CLT": "1"})
        self.assertEqual(res.returncode, 1)
        self.assertIn("Xcode Command Line Tools", res.stdout)

    def test_normal_mode_triggers_xcode_clt_installer_and_exits_one(self) -> None:
        res = self._run_setup(extra_env={"TEST_NO_CLT": "1"})
        self.assertEqual(res.returncode, 1)
        self.assertIn("xcode-select --install", self._log_lines())

    def test_clean_environment_installs_missing_tools_and_zshrc_once(self) -> None:
        # Place an outdated git (2.20.0) so upgrade via Homebrew is deterministically exercised
        # even when host /usr/bin/git is newer.
        self._write_bin("git", '#!/bin/sh\nif [ "$1" = "--version" ]; then echo "git version 2.20.0"; exit 0; fi\nexit 0\n')
        # Brew exists and installs stub binaries on `brew install`
        self._write_bin(
            "brew",
            '#!/bin/sh\n'
            'if [ "$1" = "shellenv" ]; then exit 0; fi\n'
            'echo "brew $*" >> "$TEST_LOG"\n'
            'if [ "$1" = "install" ]; then\n'
            '  case "$2" in\n'
            '    git)\n'
            f'      printf \'#!/bin/sh\\nif [ "$1" = "--version" ]; then echo "git version 2.47.0"; fi\\nexit 0\\n\' > "{self.bin}/git"\n'
            f'      chmod +x "{self.bin}/git" ;;\n'
            '    python@3.12)\n'
            f'      printf \'#!/bin/sh\\nif [ "$1" = "--version" ]; then echo "Python 3.12.7"; fi\\nexit 0\\n\' > "{self.bin}/python3"\n'
            f'      chmod +x "{self.bin}/python3" ;;\n'
            '    --cask)\n'
            f'      printf \'#!/bin/sh\\nif [ "$1" = "--list-extensions" ]; then exit 0; fi\\necho "code $*" >> "$TEST_LOG"\\nexit 0\\n\' > "{self.bin}/code"\n'
            f'      chmod +x "{self.bin}/code" ;;\n'
            '    gh)\n'
            f'      printf \'#!/bin/sh\\nexit 0\\n\' > "{self.bin}/gh"\n'
            f'      chmod +x "{self.bin}/gh" ;;\n'
            '  esac\n'
            'fi\n'
            'exit 0\n',
        )
        res = self._run_setup()
        self.assertEqual(res.returncode, 0, res.stderr + res.stdout)
        logs = self._log_lines()
        self.assertIn("brew install git", logs)
        self.assertTrue(any(line.startswith("dotnet-install --version 10.0.403") for line in logs))
        self.assertIn("dotnet tool install --global dotnet-coverage", logs)
        self.assertIn("brew install --cask visual-studio-code", logs)
        self.assertIn("code --install-extension ms-dotnettools.csharp", logs)
        self.assertIn("brew install gh", logs)
        zshrc = (self.home / ".zshrc").read_text(encoding="utf-8")
        self.assertEqual(zshrc.count("# codeView .NET SDK"), 1)

        # Second run should be idempotent (no duplicate .zshrc block, no re-install)
        res2 = self._run_setup()
        self.assertEqual(res2.returncode, 0, res2.stderr + res2.stdout)
        zshrc2 = (self.home / ".zshrc").read_text(encoding="utf-8")
        self.assertEqual(zshrc2.count("# codeView .NET SDK"), 1)

    def test_sdk_version_boundaries(self) -> None:
        cases = [
            ("10.0.402", 1),           # lower patch
            ("10.0.403", 0),           # exact boundary
            ("10.0.409", 0),           # higher patch in same feature band
            ("10.0.500", 1),           # different feature band
            ("10.0.403-preview.1", 1), # prerelease rejected
        ]
        for ver, expected in cases:
            with self.subTest(sdk=ver):
                self._populate_all_tools(sdk_versions=[ver])
                res = self._run_setup("--check-only")
                self.assertEqual(res.returncode, expected, f"sdk={ver}\n{res.stdout}\n{res.stderr}")

    def test_git_version_boundaries(self) -> None:
        for ver, expected in [("2.22.9", 1), ("2.23.0", 0)]:
            with self.subTest(git=ver):
                self._populate_all_tools(git_version=ver)
                res = self._run_setup("--check-only")
                self.assertEqual(res.returncode, expected, f"git={ver}\n{res.stdout}\n{res.stderr}")

    def test_skip_ide_and_skip_restore(self) -> None:
        self._populate_all_tools(extensions=[])
        res = self._run_setup("--skip-ide", "--skip-restore")
        self.assertEqual(res.returncode, 0, res.stderr + res.stdout)
        logs = self._log_lines()
        self.assertFalse(any("code --install-extension" in line for line in logs))
        self.assertFalse(any(line.startswith("dotnet restore") for line in logs))
        self.assertFalse(any(line.startswith("dotnet tool restore") for line in logs))

    def test_restore_failure_propagates_nonzero(self) -> None:
        self._populate_all_tools()
        res = self._run_setup(extra_env={"TEST_RESTORE_EXIT": "7"})
        self.assertEqual(res.returncode, 7)


class WindowsAndRepoSetupContractTests(unittest.TestCase):
    def test_setup_mac_is_executable_and_lf(self) -> None:
        mac = ROOT / "setup-mac.sh"
        raw = mac.read_bytes()
        self.assertNotIn(b"\r\n", raw, "setup-mac.sh must use LF line endings")
        if os.name != "nt":
            self.assertTrue(bool(mac.stat().st_mode & stat.S_IXUSR), "setup-mac.sh must be executable")

    def test_setup_windows_bat_is_crlf_and_delegates_to_ps1(self) -> None:
        bat = ROOT / "setup-windows.bat"
        raw = bat.read_bytes()
        self.assertIn(b"\r\n", raw, "setup-windows.bat must use CRLF line endings")
        self.assertEqual(raw.replace(b"\r\n", b"").count(b"\n"), 0, "setup-windows.bat must not contain bare LF")
        text = raw.decode("ascii")
        self.assertIn(r"tools\setup-windows.ps1", text)
        self.assertIn("exit /b %ERRORLEVEL%", text)

    def test_setup_windows_ps1_contains_required_checks(self) -> None:
        ps1 = (ROOT / "tools" / "setup-windows.ps1").read_text(encoding="utf-8")
        for token in [
            "global.json",
            "Test-SdkVersionSatisfies",
            "vswhere.exe",
            "Microsoft.VisualStudio.Component.VC.Tools.x86.x64",
            "Microsoft.VisualStudio.2022.BuildTools",
            "Python.Python.3.12",
            "py.exe",
            "Git.Git",
            "dotnet-install.ps1",
            "dotnet-coverage",
            r".vscode\extensions.json",
            "Microsoft.VisualStudioCode",
            "GitHub.cli",
            "--check-only",
            "--skip-ide",
            "--skip-restore",
            "--help",
            "--locked-mode",
        ]:
            self.assertIn(token, ps1, f"Missing expected token in setup-windows.ps1: {token}")

    def test_gitattributes_configures_setup_script_eol(self) -> None:
        attrs = (ROOT / ".gitattributes").read_text(encoding="utf-8").splitlines()
        self.assertIn("setup-mac.sh text eol=lf", attrs)
        self.assertIn("setup-windows.bat text eol=crlf", attrs)


if __name__ == "__main__":
    unittest.main()
