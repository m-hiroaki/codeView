using System.ComponentModel;
using System.Diagnostics;
using CodeView.Diagnostics;
using CodeView.Navigation;

namespace CodeView.Tests.Diagnostics;

[NonParallelizable]
internal sealed class DiagnosticLoggingNavigationTests
{
    private DirectoryInfo? _tempDir;

    [SetUp]
    public void SetUp()
    {
        AppLog.ResetForTest();
        _tempDir = Directory.CreateTempSubdirectory("codeview-diag-nav-");
    }

    [TearDown]
    public void TearDown()
    {
        AppLog.ResetForTest();
        _tempDir?.Delete(recursive: true);
    }

    [Test]
    public async Task LanguageServerSessionDrainsStderrOver200LinesWithoutDeadlock()
    {
        var logFile = Path.Combine(_tempDir!.FullName, "lsp.log");
        var options = new LogOptions(true, LogLevels.Default, logFile, false, null, false);
        Assert.That(AppLog.Initialize(options), Is.True);

        var scriptPath = await CreateFakeLspScriptAsync(_tempDir.FullName, emitStderrLines: 240);
        await using (var session = new LanguageServerSession(
            scriptPath, [], _tempDir.FullName, static (_, _) => { }, serverLabel: "fake"))
        {
            var reply = await session.UseAsync((transport, ct) => transport.RequestAsync("ping", null, ct), CancellationToken.None);
            Assert.That(reply.GetProperty("ok").GetBoolean(), Is.True);
        }

        AppLog.Shutdown(TimeSpan.FromSeconds(2));
        var content = await File.ReadAllTextAsync(logFile);
        Assert.That(content, Does.Contain("[LSP.Lifecycle] started server=fake"));
        Assert.That(content, Does.Contain("[LSP.Stderr] server=fake"));
        Assert.That(content, Does.Contain("stderr limit reached (200 lines); draining silently"));
    }

    [Test]
    public async Task RoslynAndClangdObserveRecordDiagnosticsAndMessagesWhenEnabled()
    {
        var logFile = Path.Combine(_tempDir!.FullName, "semantic.log");
        var options = new LogOptions(true, LogLevels.All, logFile, false, null, false);
        Assert.That(AppLog.Initialize(options), Is.True);

        var clangdLogArgSeen = false;
        var scriptPath = await CreateFakeLspScriptAsync(
            _tempDir.FullName,
            emitStderrLines: 0,
            onInitNotification: true);

        var clangd = new ClangdNavigation(_tempDir.FullName, null, Path.Combine(_tempDir.FullName, "cache"));
        await using (var session = clangd.CreateSession(scriptPath))
        {
            var reply = await session.UseAsync((transport, ct) => transport.RequestAsync("ping", null, ct), CancellationToken.None);
            clangdLogArgSeen = reply.GetProperty("sawInfo").GetBoolean();
        }

        var dummySln = Path.Combine(_tempDir.FullName, "dummy.sln");
        await File.WriteAllTextAsync(dummySln, string.Empty);
        var roslyn = new RoslynNavigation(_tempDir.FullName, dummySln);
        await using (var session = roslyn.CreateSession(scriptPath))
        {
            await session.UseAsync((transport, ct) => transport.RequestAsync("emitRoslyn", null, ct), CancellationToken.None);
        }

        AppLog.Shutdown(TimeSpan.FromSeconds(2));
        var content = await File.ReadAllTextAsync(logFile);
        Assert.That(clangdLogArgSeen, Is.True);
        Assert.That(content, Does.Contain("logArg=--log=info"));
        Assert.That(content, Does.Contain("publishDiagnostics errors=1"));
        Assert.That(content, Does.Contain("sample-diag-error"));
        Assert.That(content, Does.Contain("roslyn-log-error"));
    }

    [TestCase("error", "ClangdDocumentHasErrors", "現在の本文の解析でコンパイルエラーが発生しています。")]
    [TestCase("none", "ClangdDocumentNotReady", "現在の本文の解析状態を確認できませんでした。")]
    [TestCase("warning", null, null)]
    public async Task ClangdNavigationDistinguishesDiagnosticErrorsFromNotReady(
        string diagnosticMode, string? expectedReasonCode, string? expectedStatus)
    {
        var logFile = Path.Combine(_tempDir!.FullName, $"clangd-partial-{diagnosticMode}.log");
        var options = new LogOptions(true, LogLevels.Default, logFile, false, null, false);
        Assert.That(AppLog.Initialize(options), Is.True);

        var workspace = Directory.CreateDirectory(Path.Combine(_tempDir.FullName, "src")).FullName;
        var source = Path.Combine(workspace, "entry.c");
        const string text = "int calc(void) { return 0; }\n";
        await File.WriteAllTextAsync(source, text);
        var configuration = Path.Combine(workspace, "compile_commands.json");
        await File.WriteAllTextAsync(configuration,
            """[{"directory":".","file":"entry.c","arguments":["clang","-c","entry.c"]}]""");

        var scriptPath = await CreateFakeClangdSearchScriptAsync(_tempDir.FullName, diagnosticMode);
        var clangd = new ClangdNavigation(workspace, configuration, Path.Combine(_tempDir.FullName, "cache"));
        var uri = new Uri(LspFilePath.Resolve(source)).AbsoluteUri;

        await using (var session = clangd.CreateSession(scriptPath))
        {
            // First search transitions backgroundIndexProgress to end (and emits diagnostics for version 1)
            var first = await clangd.SearchAsync(session, SemanticOperation.References, uri, "c", 1, text,
                _ => new(0, 4), CancellationToken.None);
            // Second search runs with index ready and same document version (so documentWasReady reflects version 1 diagnostics)
            var second = await clangd.SearchAsync(session, SemanticOperation.References, uri, "c", 1, text,
                _ => new(0, 4), CancellationToken.None);

            if (expectedReasonCode is null)
            {
                Assert.That(second.IsPartial, Is.False);
                Assert.That(second.Status, Is.Null);
            }
            else
            {
                Assert.That(second.IsPartial, Is.True);
                Assert.That(second.Status, Is.EqualTo(expectedStatus));
            }

            if (diagnosticMode == "error")
            {
                // Even on a fresh version where diagnostics arrive mid-request (documentWasReady == false),
                // compile errors on the current version must report ClangdDocumentHasErrors.
                var third = await clangd.SearchAsync(session, SemanticOperation.References, uri, "c", 2, text + "\n",
                    _ => new(0, 4), CancellationToken.None);
                Assert.That(third.IsPartial, Is.True);
                Assert.That(third.Status, Is.EqualTo(expectedStatus));
            }

            _ = first;
        }

        AppLog.Shutdown(TimeSpan.FromSeconds(2));
        var content = await File.ReadAllTextAsync(logFile);
        if (expectedReasonCode is not null)
            Assert.That(content, Does.Contain($"partial result op=References reason={expectedReasonCode}"));
    }

    private static async Task<string> CreateFakeClangdSearchScriptAsync(string root, string diagnosticMode)
    {
        var python = await ResolvePythonAsync().ConfigureAwait(false);
        var py = Path.Combine(root, $"fake_clangd_{diagnosticMode}.py");
        var source = """
            import json, sys

            mode = "__MODE__"
            last_doc_uri = None
            last_doc_ver = 0

            def read_msg():
                headers = {}
                while True:
                    line = sys.stdin.buffer.readline()
                    if not line:
                        return None
                    if line in (b"\r\n", b"\n"):
                        break
                    k, v = line.decode("ascii").split(":", 1)
                    headers[k.strip().lower()] = v.strip()
                n = int(headers.get("content-length", "0"))
                if n <= 0:
                    return None
                return json.loads(sys.stdin.buffer.read(n).decode("utf-8"))

            def write_msg(obj):
                data = json.dumps(obj).encode("utf-8")
                sys.stdout.buffer.write(f"Content-Length: {len(data)}\r\n\r\n".encode("ascii") + data)
                sys.stdout.buffer.flush()

            while True:
                msg = read_msg()
                if msg is None:
                    break
                method = msg.get("method")
                mid = msg.get("id")
                params = msg.get("params") or {}
                if method == "initialize":
                    write_msg({"jsonrpc": "2.0", "id": mid, "result": {"capabilities": {"positionEncoding": "utf-16", "callHierarchyProvider": True}}})
                elif method == "initialized":
                    write_msg({"jsonrpc": "2.0", "method": "$/progress", "params": {"token": "backgroundIndexProgress", "value": {"kind": "end"}}})
                elif method == "textDocument/didOpen":
                    td = params.get("textDocument") or {}
                    last_doc_uri = td.get("uri")
                    last_doc_ver = td.get("version", 1)
                elif method == "textDocument/didChange":
                    td = params.get("textDocument") or {}
                    last_doc_uri = td.get("uri")
                    last_doc_ver = td.get("version", last_doc_ver + 1)
                elif method == "textDocument/references":
                    if mode == "error":
                        write_msg({"jsonrpc": "2.0", "method": "textDocument/publishDiagnostics", "params": {"uri": last_doc_uri, "version": last_doc_ver, "diagnostics": [{"severity": 1, "message": "'io.h' file not found"}]}})
                    elif mode == "warning":
                        write_msg({"jsonrpc": "2.0", "method": "textDocument/publishDiagnostics", "params": {"uri": last_doc_uri, "version": last_doc_ver, "diagnostics": [{"severity": 2, "message": "unused variable"}]}})
                    write_msg({"jsonrpc": "2.0", "id": mid, "result": []})
                elif method == "shutdown":
                    write_msg({"jsonrpc": "2.0", "id": mid, "result": None})
                elif method == "exit":
                    break
            """.Replace("__MODE__", diagnosticMode, StringComparison.Ordinal);
        await File.WriteAllTextAsync(py, source).ConfigureAwait(false);

        if (OperatingSystem.IsWindows())
        {
            var bat = Path.Combine(root, $"fake_clangd_{diagnosticMode}.cmd");
            await File.WriteAllTextAsync(bat, $"@echo off\r\n\"{python}\" \"{py}\" %*\r\n").ConfigureAwait(false);
            return bat;
        }
        else
        {
            var sh = Path.Combine(root, $"fake_clangd_{diagnosticMode}.sh");
            await File.WriteAllTextAsync(sh, $"#!/bin/sh\nexec \"{python}\" \"{py}\" \"$@\"\n").ConfigureAwait(false);
            File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return sh;
        }
    }

    private static async Task<string> CreateFakeLspScriptAsync(string root, int emitStderrLines, bool onInitNotification = false)
    {
        var python = await ResolvePythonAsync().ConfigureAwait(false);
        var py = Path.Combine(root, "fake_lsp.py");
        var source = """
            import json, sys

            saw_info = "--log=info" in sys.argv

            def read_msg():
                headers = {}
                while True:
                    line = sys.stdin.buffer.readline()
                    if not line:
                        return None
                    if line in (b"\r\n", b"\n"):
                        break
                    k, v = line.decode("ascii").split(":", 1)
                    headers[k.strip().lower()] = v.strip()
                n = int(headers.get("content-length", "0"))
                if n <= 0:
                    return None
                return json.loads(sys.stdin.buffer.read(n).decode("utf-8"))

            def write_msg(obj):
                data = json.dumps(obj).encode("utf-8")
                sys.stdout.buffer.write(f"Content-Length: {len(data)}\r\n\r\n".encode("ascii") + data)
                sys.stdout.buffer.flush()

            stderr_lines = __STDERR_LINES__
            for i in range(stderr_lines):
                sys.stderr.write(f"fake-stderr-line-{i}\n")
            if stderr_lines:
                sys.stderr.flush()

            while True:
                msg = read_msg()
                if msg is None:
                    break
                method = msg.get("method")
                mid = msg.get("id")
                if method == "initialize":
                    write_msg({"jsonrpc": "2.0", "id": mid, "result": {"capabilities": {"positionEncoding": "utf-16", "callHierarchyProvider": False}}})
                elif method == "ping":
                    if __EMIT_DIAG__:
                        write_msg({"jsonrpc": "2.0", "method": "textDocument/publishDiagnostics", "params": {"uri": "file:///a.cpp", "version": 1, "diagnostics": [{"severity": 1, "message": "sample-diag-error"}]}})
                    write_msg({"jsonrpc": "2.0", "id": mid, "result": {"ok": True, "sawInfo": saw_info}})
                elif method == "emitRoslyn":
                    write_msg({"jsonrpc": "2.0", "method": "window/logMessage", "params": {"type": 1, "message": "roslyn-log-error"}})
                    write_msg({"jsonrpc": "2.0", "id": mid, "result": {"ok": True}})
                elif method == "shutdown":
                    write_msg({"jsonrpc": "2.0", "id": mid, "result": None})
                elif method == "exit":
                    break
            """
            .Replace("__STDERR_LINES__", emitStderrLines.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("__EMIT_DIAG__", onInitNotification ? "True" : "False", StringComparison.Ordinal);
        await File.WriteAllTextAsync(py, source).ConfigureAwait(false);

        if (OperatingSystem.IsWindows())
        {
            var bat = Path.Combine(root, "fake_lsp.cmd");
            await File.WriteAllTextAsync(bat, $"@echo off\r\n\"{python}\" \"{py}\" %*\r\n").ConfigureAwait(false);
            return bat;
        }
        else
        {
            var sh = Path.Combine(root, "fake_lsp.sh");
            await File.WriteAllTextAsync(sh, $"#!/bin/sh\nexec \"{python}\" \"{py}\" \"$@\"\n").ConfigureAwait(false);
            File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return sh;
        }
    }

    private static async Task<string> ResolvePythonAsync()
    {
        var candidates = OperatingSystem.IsWindows()
            ? new (string FileName, string[] PrefixArgs)[] { ("py", ["-3"]), ("python", []) }
            : new (string FileName, string[] PrefixArgs)[] { ("python3", []) };

        foreach (var (fileName, prefixArgs) in candidates)
        {
            try
            {
                var options = new ProcessStartInfo(fileName)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                };
                foreach (var arg in prefixArgs)
                    options.ArgumentList.Add(arg);
                options.ArgumentList.Add("-c");
                options.ArgumentList.Add("import sys; print(sys.executable)");
                using var launcher = Process.Start(options);
                if (launcher is null) continue;
                var python = (await launcher.StandardOutput.ReadToEndAsync().ConfigureAwait(false)).Trim();
                await launcher.WaitForExitAsync().ConfigureAwait(false);
                if (launcher.ExitCode == 0 && !string.IsNullOrWhiteSpace(python))
                    return python;
            }
            catch (Win32Exception) { }
        }

        throw new InvalidOperationException("Python 3 executable could not be resolved for fake LSP test.");
    }
}
