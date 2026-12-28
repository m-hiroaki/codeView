"""Run isolated native reference-search checks; no performance or physical-input acceptance."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import time

CHECKS = [
    'cli-first-folder-and-both-files-open', 'cli-status-reports-missing-and-skipped-folder',
    'cli-original-path-position-and-encoding-visible', 'chrome-menu-hidden-until-requested', 'chrome-menu-shared-groups',
    'chrome-menu-compact-header-fits-row',
    'settings-dialog-cancel-does-not-write', 'settings-dialog-saves-only-after-confirmation',
    'original-readonly-document', 'identifier-click-highlights-whole-word', 'identifier-highlights-short-document-without-rail',
    'identifier-click-preserves-drag-selection', 'identifier-click-blank-clears', 'identifier-rail-spans-first-middle-and-last-line',
    'identifier-rail-preserves-scrollbar-hit', 'identifier-and-explicit-search-coexist', 'identifier-escape-clears-highlights-and-rail',
    'editor-context-menu-attached-strictly-to-editor', 'editor-context-menu-readonly-items',
    'editor-context-menu-reveal-label-matches-os',
    'editor-context-menu-gutter-suppressed', 'editor-context-menu-blank-space-reveals-only',
    'editor-context-menu-punctuation-reveals-only',
    'editor-context-menu-right-click-moves-caret-and-enables-navigation',
    'editor-context-menu-preserves-selection-and-enables-all',
    'editor-context-menu-references-preserves-readonly', 'editor-context-menu-multiline-enables-copy-only',
    'editor-context-menu-and-file-menu-reveal-active-file',
    'editor-context-menu-and-file-menu-open-in-default-text-editor',
    'go-to-line-menu-gesture-and-status-button', 'go-to-line-status-click-opens-overlay',
    'go-to-line-invalid-input-shows-error', 'go-to-line-jumps-with-column-and-history',
    'go-to-line-shortcut-and-escape',
    'split-view-single-pane-no-right-control', 'split-view-shortcut-splits-and-shares-document',
    'split-view-f6-suppressed-during-editor-ime', 'split-view-f6-switches-active-pane-and-independent-caret',
    'split-view-right-pane-ctrl-wheel-zooms-both-panes', 'split-view-narrow-680-layout-no-overflow',
    'split-view-tab-drag-moves-between-panes-and-cancels-cleanly',
    'split-view-tab-drag-moves-between-panes-and-cancels-cleanly-roundtrip',
    'split-view-tab-drag-pending-out-of-grid-and-window-no-leak',
    'split-view-unsplit-detaches-right-pane',
    'split-view-tab-drag-single-tab-disabled',
    'split-view-tab-drag-reorder-and-cancel-preserves-selection',
    'split-view-tab-drag-single-pane-split-left-right-and-center-cancel',
    'chrome-menu-alt-repeat-waits-for-release', 'chrome-menu-alt-releases-and-focuses-menu',
    'chrome-menu-arrow-selects-group', 'chrome-menu-enter-opens-group',
    'chrome-menu-submenu-matches-bar-font-size', 'chrome-menu-escape-restores-editor-focus',
    'chrome-menu-alt-combination-keeps-editor-focus',
    'reading-current-line-uses-editor-layer',
    'syntax-colors-visible', 'f1-source-identifier', 'fixed-reference-options',
    'all-text-case-sensitive-word-results', 'visible-name-match-disclaimer', 'search-preserves-source',
    'menu-selection-reference-search', 'result-enter-original-cp932-selection',
    'syntax-detaches-for-unsupported-tab', 'result-enter-editor-focus',
    'invalid-selection-keeps-results', 'unicode-selection-and-word-boundaries',
    'identifier-before-f12-definition', 'f12-single-definition-auto-selection', 'f12-single-definition-closes-open-panel',
    'definition-menu-multiple-candidates',
    'definition-enter-original-selection', 'jump-history-shortcut-restores-origin',
    'jump-history-shortcut-restores-destination', 'jump-history-menu-restores-destination',
    'in-file-deferred-focus-preserves-newer-input',
    'in-file-shortcut-focus', 'in-file-ime-client',
    'in-file-preedit-escape-keeps-panel', 'in-file-preedit-does-not-search', 'in-file-committed-input-matches',
    'in-file-enter-selects-wrapped-match', 'in-file-late-move-preserves-newer-input', 'in-file-escape-restores-editor',
    'folder-deferred-focus-preserves-newer-input', 'folder-shortcut-focus', 'folder-ime-client',
    'folder-preedit-enter-does-not-search',
    'folder-edited-input-shows-applied-conditions', 'folder-enter-starts-search', 'folder-escape-cancels-with-panel-visible',
    'folder-close-shortcut-keeps-running-search', 'folder-enter-retries-committed-query', 'folder-run-updates-applied-conditions',
    'folder-results-docked-right', 'folder-drag-resizes-results', 'folder-narrow-result-shows-file-position-and-match',
    'folder-close-shortcut-uses-two-keys-and-updates-labels', 'folder-hide-releases-column',
    'folder-close-shortcut-does-not-reopen', 'folder-show-restores-width',
    'tree-drag-resizes-width', 'tree-hide-releases-column', 'tree-show-restores-width',
    'tree-toggle-button-and-menu-initial-state', 'tree-toggle-button-hides-and-keeps-position',
    'tree-shortcut-reopens-and-restores-width', 'tree-quickopen-focus-before-shortcut-close',
    'tree-shortcut-close-restores-editor-focus', 'tree-toggle-reopens-for-following-checks',
    'symbol-jump-syncs-file-tree-selection',
    'tree-parent-disabled-without-workspace', 'missing-workspace-guidance',
    'syntax-long-line-stays-plain', 'syntax-closed-tab-result-discarded',
    'syntax-colored-immediately-on-open-and-tab-switch',
    'reload-external-update-keeps-open-snapshot', 'reload-wrong-encoding-keeps-document',
    'reload-cp932-replaces-document', 'reload-deleted-file-keeps-document-and-caret',
    'reload-shorter-document-clamps-caret',
    'tree-root-direct-filtered-and-tab-preserved',
    'tree-parent-button-fits-minimum-width-and-tooltip',
    'tree-parent-button-opens-parent-and-selects-child',
    'tree-right-expands-selected-folder',
    'tree-language-icon-visible-without-disclosure-button',
    'tree-folder-icon-visible-and-expanded-for-folders-only',
    'tree-compact-row-spacing',
    'tree-left-selects-parent', 'tree-left-collapses-folder',
    'tree-folder-icon-switches-to-closed-on-collapse',
    'tree-background-and-disclosure-double-tap-ignored', 'tree-disclosure-edge-hits-button',
    'tree-double-tap-uses-hit-row-and-shows-empty',
    'tree-enter-opens-source', 'tree-enter-focuses-editor', 'tree-open-preserves-newer-search-focus',
    'tree-f5-refreshes-branch-and-keeps-document',
    'tree-virtualizes-offscreen-items', 'tree-scroll-realizes-offscreen-file',
    'tabs-same-name-distinct-labels', 'tabs-compact-height-and-close-button', 'reading-only-selected-tab-has-underline',
    'tabs-selection-attaches-document', 'tabs-repeat-open-reuses-document',
    'tabs-ctrl-tab-wraps-and-focuses-editor', 'tabs-ctrl-shift-tab-wraps-back',
    'tabs-close-button-keeps-active-document', 'tabs-close-shortcut-from-search-closes-only-active-tab',
    'tabs-close-shortcut-clears-last-tab',
    'empty-view-offers-file-and-folder', 'ink-open-buttons-show-primary-and-secondary',
    'ink-button-ring-follows-keyboard-focus', 'document-view-hides-empty-actions',
    'tabs-overflow-scrollbar-below-items', 'tabs-overflow-compact-bar-scrolls', 'tabs-overflow-restores-compact-height',
    'tab-view-distinct-scroll-offsets', 'line-number-gap-without-separator-after-horizontal-scroll',
    'tab-view-restores-first-caret-and-scroll',
    'tab-view-restores-first-search-conditions', 'tab-view-restores-second-caret-and-scroll',
    'tab-view-restores-second-search-conditions', 'tab-view-rapid-query-change-then-switch-keeps-current-results',
    'tab-view-reopened-search-uses-last-query', 'tab-view-close-releases-source-and-restores-search',
    'workspace-first-root-search-results', 'workspace-switch-replaces-tree',
    'workspace-switch-closes-open-tabs',
    'workspace-switch-invalidates-previous-results', 'workspace-old-row-cannot-replace-current-view',
    'workspace-rapid-replacement-publishes-last-search-only', 'workspace-search-uses-new-root', 'search-double-tap-background-does-not-open-selection',
    'search-double-tap-opens-hit-and-selects-text', 'search-double-tap-stale-hit-keeps-document-without-selection',
    'workspace-close-preserves-open-tabs',
    'tree-links-visible-in-name-order', 'tree-folder-link-does-not-expand',
    'tree-links-not-followed-by-workspace-search', 'tree-file-link-explicitly-opens',
    'tree-folder-link-explicit-root-and-cycle-blocked', 'tree-search-resolves-explicit-root',
    'drop-move-only-rejected', 'drop-mixed-invalid-rejected-atomically', 'drop-over-limit-reports-rejection',
    'drop-file-and-first-folder-open-read-only', 'drop-overlay-shows-on-drag-and-ignores-nonfile-items',
    'single-file-loading-status-is-bound', 'single-file-empty-is-readable',
    'single-file-binary-is-rejected-with-status', 'single-file-valid-open-recovers-after-failure',
    'status-message-shares-single-row-with-readonly', 'status-long-message-preserves-editor-and-tooltip',
    'syntax-large-source-visible-without-color', 'syntax-large-source-search-selects-original-tail',
    'workspace-large-regex-result-is-committed-at-original-tail',
    'workspace-large-result-reuses-tab-and-selects-original-tail', 'workspace-large-results-clear-keeps-document',
    'method-definition-partial-search-does-not-auto-jump', 'method-definition-excludes-comment-and-string',
    'method-reference-includes-comment-and-string',
    'basic-definition-ClassTarget', 'basic-definition-StructTarget', 'basic-definition-InterfaceTarget',
    'basic-definition-EnumTarget', 'basic-definition-RecordTarget', 'basic-definition-DelegateTarget',
    'basic-definition-PropertyTarget', 'basic-definition-FieldTarget', 'basic-definition-missing-keeps-source',
    'c-f12-jumps-to-body-without-opening-panel', 'cpp-f12-chooses-among-c-and-cpp-definitions',
    'cpp-candidate-enter-opens-original-header-position', 'cpp-tags-wait-for-menu', 'cpp-tags-created-by-menu',
    'cpp-tags-rank-explicit-qualifiers', 'cpp-tags-reused-after-workspace-reopen',
    'original-copy-keeps-mixed-newlines-and-unicode', 'original-copy-empty-final-line-keeps-clipboard',
    'bracket-folds-default-expanded', 'bracket-fold-marker-uses-reading-palette',
    'bracket-fold-right-click-keeps-expanded', 'bracket-fold-click-hides-lines-and-keeps-original-numbering',
    'bracket-fold-click-expands', 'bracket-fold-nested-state-and-original-text',
    'bracket-fold-copy-includes-hidden-original', 'bracket-fold-clears-on-plain-tab',
    'bracket-fold-restores-on-tab-return', 'bracket-fold-file-search-expands-ancestors',
    'bracket-fold-definition-jump-expands-target',
    'bracket-guide-skips-preprocessor-text-lines',
    'reading-font-defaults-to-13-dip',
    'reading-font-control-wheel-enlarges-and-keeps-source-position', 'reading-font-control-wheel-reduces-source',
    'reading-font-normal-wheel-still-scrolls', 'reading-font-view-menu-adjusts-source',
    'reading-font-shortcut-enlarges-source-and-is-listed', 'reading-font-shortcut-reduces-source-and-is-listed',
    'reading-font-enlarges-markdown-text', 'reading-font-reset-restores-markdown-and-source',
    'reading-font-shortcuts-adjust-rendered-markdown',
    'markdown-find-highlights-rendered-text', 'markdown-find-next-navigates-matches',
    'markdown-find-previous-navigates-matches', 'markdown-find-omits-hidden-link-target',
    'markdown-find-escape-preserves-preview', 'markdown-source-find-retains-original-search',
    'markdown-open-avoids-source-surface-flicker',
    'markdown-contents-visible-beside-document-by-default', 'markdown-contents-shares-right-column-with-results',
    'header-toggle-buttons-show-readable-active-state',
    'right-sidebar-height-splitter-redistributes-space', 'markdown-contents-kept-when-search-results-closed',
    'right-sidebar-height-restored-after-reopening', 'right-sidebar-height-splitter-keeps-both-panes-usable',
    'markdown-contents-button-keeps-search-results', 'markdown-contents-closing-right-column-restores-document-width',
    'markdown-contents-shortcut-opens-and-focuses', 'markdown-contents-arrow-selects-heading',
    'markdown-contents-enter-jumps-and-keeps-sidebar', 'markdown-contents-click-jumps-and-keeps-sidebar',
    'markdown-contents-escape-hides',
    'markdown-contents-shortcut-also-hides', 'markdown-wide-view-centers-readable-column', 'markdown-contents-hidden-without-headings',
    'markdown-lightbox-opens-zooms-and-closes-on-mermaid', 'markdown-lightbox-opens-local-image-and-closes-via-button',
    'markdown-lightbox-closes-on-accepted-file-drop', 'markdown-context-menu-reveals-active-file',
    'markdown-context-menu-opens-in-default-text-editor',
    'markdown-context-menu-first-open-fits-popup',
    'symbols-default-visible-with-hierarchy', 'symbols-filter-narrows-rows', 'symbols-escape-clears-filter',
    'symbols-escape-hides-and-focuses-editor', 'symbols-shortcut-opens-and-focuses-filter',
    'symbols-click-jumps-and-keeps-panel', 'symbols-enter-jumps-to-selected',
    'symbols-supports-cpp-and-headers', 'symbols-line-count-badge-for-bodies-only',
    'symbols-hides-for-unsupported-and-restores',
    'symbols-shares-right-column-with-search', 'symbols-shortcut-hides-and-keeps-session-state',
    'filetree-sticky-hidden-at-top', 'filetree-sticky-pins-ancestors-with-cap',
    'filetree-sticky-shows-expanded-folder-icons',
    'filetree-sticky-click-jumps-to-folder', 'filetree-sticky-disclosure-collapses-folder',
    'filetree-sticky-hides-during-quick-open', 'filetree-sticky-clears-on-workspace-close',
    'all-input-sha256-unchanged',
]


STICKY_SCROLL_CHECKS = [
    'sticky-scroll-pins-method', 'sticky-scroll-two-hit-transparent-lines', 'sticky-scroll-retains-syntax-colors-and-lines',
    'sticky-scroll-boundary-8', 'sticky-scroll-boundary-11', 'sticky-scroll-boundary-14',
    'sticky-scroll-reverse', 'sticky-scroll-boundary-2', 'sticky-scroll-preserves-viewport-and-selection',
    'sticky-scroll-boundary-6', 'sticky-scroll-clears-unsupported-tab',
    'sticky-scroll-follows-restored-tab', 'sticky-scroll-follows-reload', 'sticky-scroll-renewed-syntax-colors',
    'sticky-scroll-fits-minimum-width', 'sticky-scroll-definition-target-visible',
    'sticky-scroll-active-before-toggle', 'sticky-scroll-menu-off-preserves-offset',
    'sticky-scroll-menu-on-restores-header', 'sticky-scroll-off-suppresses-in-flight-analysis',
    'sticky-c-struct-original-declaration', 'sticky-c-standalone-function-line',
    'sticky-c-uses-source-colors', 'sticky-cpp-qualified-function-line',
    'sticky-cpp-guarded-header-two-original-lines', 'sticky-cpp-header-uses-source-colors',
    'sticky-cpp-off-keeps-viewport', 'sticky-cpp-on-restores-viewport-header',
    'sticky-cpp-leaving-class-clears-header', 'sticky-cpp-f12-target-visible',
]


SEMANTIC_CHECKS = [
    'semantic-startup-uses-simple-search', 'semantic-folder-open-enables-roslyn', 'semantic-folder-open-starts-roslyn-before-f12',
    'semantic-cs-f12-selects-original-definition', 'semantic-cs-f1-finds-symbol-reference',
    'semantic-dialog-omits-server-paths', 'semantic-invalid-project-keeps-existing-session',
    'semantic-workspace-switch-stops-server', 'semantic-manual-enable-defers-server-launch',
    'semantic-c-f12-selects-original-definition', 'semantic-c-f1-finds-symbol-reference',
    'semantic-cpp-f12-selects-original-definition', 'semantic-cpp-f1-finds-symbol-reference',
    'semantic-restarts-after-server-crash', 'semantic-switches-back-to-name-search',
    'semantic-server-active-before-app-exit',
]


def validate(report, commit, checks=CHECKS):
    if (report.get('Scenario') != 'native-reference-search' or report.get('Failure') is not None
            or commit not in report.get('ProductInformationalVersion', '')
            or report.get('DisplayMode') != 'full-document-candidate'
            or report.get('ReferenceChecks', {}).get('Passed') is not True
            or report['ReferenceChecks'].get('Checks') != checks):
        raise ValueError('Missing/failed native reference-search checks or wrong build')


def create_semantic_fixture(root, measure=False):
    managed = root / "managed"
    native = root / "native"
    managed.mkdir(parents=True)
    native.mkdir()
    sources = {
        managed / "Demo.csproj": (
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0'
            '</TargetFramework></PropertyGroup></Project>'
        ),
        managed / "Caller.cs": "class Caller { int Call() => Library.Run(1); /* Run */ }",
        managed / "Target.cs": "public class Library { public static int Run(int n) => n; }",
        native / "library.h": "int RunC(int);\nint RunCpp(int);\n",
    }
    commands = []
    for extension, compiler, symbol in (("c", "clang", "RunC"), ("cpp", "clang++", "RunCpp")):
        for title, text in (
            ("Caller", f'int use_{extension}() {{ return {symbol}(1); }}'),
            ("Target", f'int {symbol}(int n) {{ return n; }}'),
        ):
            file = native / f"{title}.{extension}"
            sources[file] = '#include <stdarg.h>\n#include "library.h"\n' + text + "\n"
            commands.append(dict(directory=str(native), file=file.name, arguments=[compiler, "-c", file.name]))
    sources[native / "compile_commands.json"] = json.dumps(commands)
    if measure:
        sources[managed / "Caller.cs"] += "\n" + "// Scroll while the language server loads the project.\n" * 600
    for file, text in sources.items():
        file.write_text(text, encoding="utf-8")
    subprocess.run(["dotnet", "restore", str(managed / "Demo.csproj"), "--ignore-failed-sources"], check=True, timeout=45)
    return list(sources)


def process_is_running(pid):
    if os.name != 'nt':
        try:
            os.kill(pid, 0)
        except ProcessLookupError:
            return False
        return True
    import ctypes
    from ctypes import wintypes
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel.OpenProcess.restype = wintypes.HANDLE
    kernel.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    handle = kernel.OpenProcess(0x00100000, False, pid)  # SYNCHRONIZE
    if not handle:
        if ctypes.get_last_error() == 87:  # ERROR_INVALID_PARAMETER, no such process
            return False
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        return kernel.WaitForSingleObject(handle, 0) == 0x102  # WAIT_TIMEOUT
    finally:
        kernel.CloseHandle(handle)


def measure_processes(args, env, log):
    """Sample the app and its descendants on macOS during an ordinary semantic GUI run."""
    samples = []
    with subprocess.Popen(args, env=env, stdout=log, stderr=subprocess.STDOUT) as child:
        deadline = time.monotonic() + 90
        try:
            while child.poll() is None:
                if time.monotonic() > deadline:
                    raise subprocess.TimeoutExpired(args, 90)
                rows = {}
                processes = subprocess.check_output(
                    ['ps', '-axo', 'pid=,ppid=,rss=,time='], text=True, timeout=5,
                )
                for line in processes.splitlines():
                    pid, parent, rss, cpu = line.split()
                    seconds = 0.0
                    for component in cpu.split(':'):
                        seconds = seconds * 60 + float(component)
                    rows[int(pid)] = (int(parent), int(rss), seconds)
                included = {child.pid}
                while True:
                    descendants = {pid for pid, (parent, _, _) in rows.items() if parent in included}
                    if descendants <= included:
                        break
                    included |= descendants
                if child.pid in rows:
                    samples.append({pid: rows[pid][1:] for pid in included if pid in rows})
                time.sleep(0.10)
        finally:
            if child.poll() is None:
                child.kill()
                child.wait()
    active = [sample for sample in samples if len(sample) > 1]
    if len(active) < 2:
        raise ValueError('No active language server was sampled')
    child_cpu = {}
    for sample in active:
        for pid, (_, cpu) in sample.items():
            if pid != child.pid:
                child_cpu[pid] = max(cpu, child_cpu.get(pid, 0))
    resources = {
        'ActiveSamples': len(active),
        'AppPeakResidentKiB': max(sample[child.pid][0] for sample in active),
        'DescendantsPeakResidentKiB': max(sum(rss for pid, (rss, _) in sample.items() if pid != child.pid) for sample in active),
        'CombinedPeakResidentKiB': max(sum(rss for rss, _ in sample.values()) for sample in active),
        'AppCpuSecondsDuringSampledActivity': active[-1][child.pid][1] - active[0][child.pid][1],
        'DescendantsObservedCpuSeconds': sum(child_cpu.values()),
    }
    return child.returncode, resources


def collect(app, output, commit, rounds=3, semantic=False, measure=False, native_aot=False):
    if not 1 <= rounds <= 10:
        raise ValueError('Use 1..10 isolated processes')
    output.mkdir(parents=True, exist_ok=False)
    product = app if native_aot else app.parent / 'codeView.dll'
    record = {'commit': commit, 'appHostSha256': hashlib.sha256(app.read_bytes()).hexdigest(),
              'productSha256': hashlib.sha256(product.read_bytes()).hexdigest(), 'runs': []}
    try:
        for number in range(1, rounds + 1):
            target = output / f'reference-{number}.json'
            env = {k: v for k, v in os.environ.items() if not k.startswith('CODEVIEW_GUI_')}
            env.update(CODEVIEW_GUI_PERF_REPORT=str(target), CODEVIEW_GUI_REFERENCE_CHECKS='1')
            fixture = output / f'reference-{number}.cli'
            first = fixture / 'first root'
            second = fixture / 'second root'
            first.mkdir(parents=True)
            second.mkdir()
            first_file = first / '最初.txt'
            last_file = second / '最後.txt'
            first_file.write_bytes('最初の本文'.encode('utf-8'))
            last_file.write_bytes('日本語の本文'.encode('cp932'))
            inputs = [first_file, last_file]
            checks = SEMANTIC_CHECKS if semantic else CHECKS
            if not semantic and env.get('CODEVIEW_CHROME_CAPTURE') == '1':
                checks = checks + STICKY_SCROLL_CHECKS
            if semantic:
                root = output / f'semantic-{number}'
                inputs.extend(create_semantic_fixture(root, measure))
                env.update(CODEVIEW_GUI_SEMANTIC_ROOT=str(root), CODEVIEW_GUI_SEMANTIC_CACHE=str(output / 'clangd-cache'))
                if measure:
                    env.update(CODEVIEW_GUI_SEMANTIC_MEASURE='1')
                for key in ('CODEVIEW_TEST_ROSLYN', 'CODEVIEW_TEST_CLANGD'):
                    env.pop(key, None)
            original_hashes = [hashlib.sha256(path.read_bytes()).hexdigest() for path in inputs]
            row = {'round': number}; record['runs'].append(row)
            args = [str(app), str(first), str(first_file), str(fixture / 'missing.txt'), str(second), str(last_file)]
            with target.with_suffix('.log').open('wb') as log:
                if measure:
                    row['exitCode'], row['Resources'] = measure_processes(args, env, log)
                else:
                    row['exitCode'] = subprocess.run(
                        args, env=env, stdout=log, stderr=subprocess.STDOUT, timeout=90,
                    ).returncode
            if target.exists():
                row['report'] = json.loads(target.read_text(encoding='utf-8-sig'))
            if row['exitCode'] != 0:
                failure = row.get('report', {}).get('Failure') or f"exit code {row['exitCode']}"
                raise RuntimeError(f'Native reference search failed: {failure}')
            validate(row.get('report', {}), commit, checks)
            if native_aot and row['report'].get('NativeAot') is not True:
                raise ValueError('The bundled acceptance probe was not Native AOT')
            if semantic:
                stopped = row['report']['ReferenceChecks']['Semantic']['ShutdownPids']
                if not stopped or any(process_is_running(pid) for pid in stopped):
                    raise ValueError('A language server survived application shutdown')
            if [hashlib.sha256(path.read_bytes()).hexdigest() for path in inputs] != original_hashes:
                raise ValueError('CLI source changed during native validation')
            row['validated'] = True
            print(f'reference-{number}: {len(checks)} checks passed', flush=True)
        record['passed'] = True
    finally:
        (output / 'runs.json').write_text(json.dumps(record, indent=2) + '\n', encoding='utf-8')


TRAIL_CHECKS = {
    'record': ['trail-default-hidden', 'trail-unused-does-not-create-storage',
               'trail-shortcut-starts-and-ignores-repeat', 'trail-back-selects-parent',
               'trail-records-both-branches', 'trail-displays-symbol-titles-with-paths',
               'trail-coexists-with-search-results', 'trail-sidebar-width-is-resizable',
               'trail-shortcut-stops-from-search-focus', 'trail-saves-explicitly'],
    'revisit': ['trail-default-hidden', 'trail-loads-after-restart', 'trail-restores-symbol-titles-after-restart',
                'trail-right-click-does-not-revisit',
                'trail-drag-outside-does-not-revisit', 'trail-drag-to-other-node-does-not-revisit',
                'trail-click-revisits-node',
                'trail-click-revisits-already-selected-node', 'trail-keyboard-selection',
                'trail-revisits-first-branch', 'trail-revisits-second-branch',
                'trail-delete-button-removes-node-without-revisit',
                'trail-context-menu-deletes-subtree',
                'trail-clear-button-clears-unsaved'],
    'limit': ['trail-default-hidden', 'trail-opens-full-timeline', 'trail-full-timeline-scrolls', 'trail-limit-stops-recording'],
}


def collect_trail(app, output, commit, rounds):
    output.mkdir(parents=True, exist_ok=False)
    for number in range(1, rounds + 1):
        workspace = output / f'trail-{number}-workspace'
        workspace.mkdir()
        files = {
            'a.cs': 'class A { void Start() { B.RunBeta(); } }',
            'b.cs': 'class B { public static void RunBeta() { C.StepCharlie(); D.StepDelta(); } }',
            'c.cs': 'class C { public static void StepCharlie() {} }',
            'd.cs': 'class D { public static void StepDelta() {} }',
        }
        for name, body in files.items():
            (workspace / name).write_bytes(body.encode('utf-8'))
        for stage, checks in TRAIL_CHECKS.items():
            target = output / f'trail-{number}-{stage}.json'
            env = {k: v for k, v in os.environ.items() if not k.startswith('CODEVIEW_GUI_')}
            store = output / f'trail-{number}-store'
            if stage == 'limit':
                saved, = store.glob('*.json')
                snapshot = json.loads(saved.read_text(encoding='utf-8'))
                snapshot['nodes'] = [snapshot['nodes'][0]] * 2000
                store = output / f'trail-{number}-full-store'
                store.mkdir()
                (store / saved.name).write_text(json.dumps(snapshot), encoding='utf-8')
            env.update(CODEVIEW_GUI_REFERENCE_CHECKS='1', CODEVIEW_GUI_TRAIL_STAGE=stage,
                       CODEVIEW_GUI_PERF_REPORT=str(target), CODEVIEW_GUI_TRAIL_STORE=str(store))
            with target.with_suffix('.log').open('wb') as log:
                completed = subprocess.run([str(app), str(workspace), str(workspace / 'a.cs')],
                                           env=env, stdout=log, stderr=subprocess.STDOUT, timeout=90)
            report = json.loads(target.read_text(encoding='utf-8-sig')) if target.exists() else {}
            if completed.returncode != 0:
                raise RuntimeError(report.get('Failure') or f'Reading Trail {stage} failed')
            validate(report, commit, checks)
            if any((workspace / name).read_bytes() != body.encode('utf-8') for name, body in files.items()):
                raise ValueError('Reading Trail changed the source workspace')
            print(f'trail-{number}-{stage}: {len(checks)} checks passed', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--app', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--commit', required=True)
    parser.add_argument('--rounds', type=int, default=3)
    parser.add_argument('--semantic', action='store_true')
    parser.add_argument('--native-aot', action='store_true')
    parser.add_argument('--measure', action='store_true')
    parser.add_argument('--trail', action='store_true')
    args = parser.parse_args()
    if args.measure and (not args.semantic or sys.platform != 'darwin'):
        parser.error('--measure requires --semantic on macOS')
    if args.native_aot and (not args.semantic or args.measure):
        parser.error('--native-aot requires --semantic without --measure')
    if args.trail:
        collect_trail(args.app.resolve(), args.output.resolve(), args.commit, args.rounds)
    else:
        collect(args.app.resolve(), args.output.resolve(), args.commit, args.rounds, args.semantic, args.measure, args.native_aot)
