using System.Text.Json;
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

        var scriptPath = CreateFakeLspScript(_tempDir.FullName, emitStderrLines: 240);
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
        var scriptPath = CreateFakeLspScript(
            _tempDir.FullName,
            emitStderrLines: 0,
            onInitNotification: true,
            expectClangdInfoFlag: true);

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

    private static string CreateFakeLspScript(string root, int emitStderrLines, bool onInitNotification = false, bool expectClangdInfoFlag = false)
    {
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
        File.WriteAllText(py, source);

        if (OperatingSystem.IsWindows())
        {
            var bat = Path.Combine(root, "fake_lsp.cmd");
            File.WriteAllText(bat, $"@echo off\r\npy -3 \"{py}\" %*\r\n");
            return bat;
        }
        else
        {
            var sh = Path.Combine(root, "fake_lsp.sh");
            File.WriteAllText(sh, $"#!/bin/sh\nexec python3 \"{py}\" \"$@\"\n");
            File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return sh;
        }
    }
}
