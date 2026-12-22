using System.Diagnostics;
using System.Text.Json;
using CodeView.Navigation;

namespace CodeView.Tests.Navigation;

internal sealed class FakeCallHierarchyLspFixture : IDisposable
{
    private const string ServerScript = """
        import json, os, sys, threading, time

        config_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "config.json")
        log_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "server.log")
        state = {"failed_incoming_once": False}
        send_lock = threading.Lock()

        def load_config():
            with open(config_path, "r", encoding="utf-8") as f:
                return json.load(f)

        def send(**message):
            data = json.dumps(dict(jsonrpc="2.0", **message)).encode()
            with send_lock:
                sys.stdout.buffer.write(f"Content-Length: {len(data)}\r\n\r\n".encode() + data)
                sys.stdout.buffer.flush()

        def log(entry):
            with open(log_path, "a", encoding="utf-8") as f:
                f.write(entry + "\n")

        def make_item(name, uri, line, col, end_col, detail=None, token="tok-1"):
            item = {
                "name": name,
                "kind": 12,
                "uri": uri,
                "range": {"start": {"line": line, "character": 0}, "end": {"line": line + 1, "character": 1}},
                "selectionRange": {"start": {"line": line, "character": col}, "end": {"line": line, "character": end_col}},
                "data": {"token": token}
            }
            if detail is not None:
                item["detail"] = detail
            return item

        while (header := sys.stdin.buffer.readline()):
            if not header.startswith(b"Content-Length: "):
                continue
            length = int(header.split(b":")[1].strip())
            while True:
                line = sys.stdin.buffer.readline()
                if line in (b"\r\n", b"\n", b""):
                    break
            message = json.loads(sys.stdin.buffer.read(length))
            method = message.get("method")
            req_id = message.get("id")
            cfg = load_config()
            log(str(method))

            if method == "initialize":
                has_cap = bool(cfg.get("callHierarchyProvider", True))
                send(id=req_id, result={"capabilities": {"positionEncoding": "utf-16", "callHierarchyProvider": has_cap}})
            elif method in ("solution/open", "project/open"):
                if not cfg.get("skipProjectInit", False):
                    send(method="workspace/projectInitializationComplete", params={})
            elif method == "textDocument/didOpen":
                doc = message["params"]["textDocument"]
                if cfg.get("sendClangdReady", False):
                    delay_ms = int(cfg.get("clangdReadyDelayMs", 0))
                    if delay_ms > 0:
                        send(method="$/progress", params={"token": "backgroundIndexProgress", "value": {"kind": "begin"}})
                        def emit_ready(doc_uri=doc["uri"], doc_ver=doc.get("version", 1)):
                            send(method="$/progress", params={"token": "backgroundIndexProgress", "value": {"kind": "end"}})
                            send(method="textDocument/publishDiagnostics", params={
                                "uri": doc_uri,
                                "version": doc_ver,
                                "diagnostics": []
                            })
                        timer = threading.Timer(delay_ms / 1000.0, emit_ready)
                        timer.daemon = True
                        timer.start()
                    else:
                        send(method="$/progress", params={"token": "backgroundIndexProgress", "value": {"kind": "end"}})
                        send(method="textDocument/publishDiagnostics", params={
                            "uri": doc["uri"],
                            "version": doc.get("version", 1),
                            "diagnostics": []
                        })
                elif cfg.get("sendClangdBeginOnly", False):
                    send(method="$/progress", params={"token": "backgroundIndexProgress", "value": {"kind": "begin"}})
                    send(method="textDocument/publishDiagnostics", params={
                        "uri": doc["uri"],
                        "version": doc.get("version", 1),
                        "diagnostics": []
                    })
            elif method == "textDocument/_vs_getProjectContexts":
                send(id=req_id, result={
                    "_vs_projectContexts": [{
                        "_vs_id": "proj-1",
                        "_vs_label": "App (net10.0)",
                        "_vs_is_miscellaneous": False
                    }],
                    "_vs_defaultIndex": 0
                })
            elif method == "textDocument/prepareCallHierarchy":
                delay_ms = int(cfg.get("prepareDelayMs", 0))
                if delay_ms > 0:
                    time.sleep(delay_ms / 1000.0)
                mode = cfg.get("prepareMode", "normal")
                uri = message["params"]["textDocument"]["uri"]
                pos = message["params"]["position"]
                if mode == "empty":
                    send(id=req_id, result=[])
                elif mode == "ambiguous":
                    col = max(0, pos["character"] - 1)
                    end_col = pos["character"] + 5
                    send(id=req_id, result=[
                        make_item("TargetA", uri, pos["line"], col, end_col, detail="App", token="a"),
                        make_item("TargetB", uri, pos["line"], col, end_col, detail="App", token="b")
                    ])
                else:
                    origin_name = cfg.get("originName", "Target")
                    origin_line = int(cfg.get("originLine", pos["line"]))
                    origin_col = int(cfg.get("originCol", pos["character"]))
                    send(id=req_id, result=[
                        make_item(origin_name, uri, origin_line, origin_col, origin_col + 6, detail="Demo", token="origin")
                    ])
            elif method == "callHierarchy/incomingCalls":
                delay_ms = int(cfg.get("incomingDelayMs", 0))
                if delay_ms > 0:
                    time.sleep(delay_ms / 1000.0)
                if cfg.get("failIncomingOnce", False) and not state["failed_incoming_once"]:
                    state["failed_incoming_once"] = True
                    send(id=req_id, error={"code": -32602, "message": "stale call hierarchy item"})
                    continue
                if cfg.get("oversizedIncoming", False):
                    send(id=req_id, result="x" * (9 * 1024 * 1024))
                    continue
                item = message["params"]["item"]
                caller_uri = cfg.get("callerUri", item["uri"])
                caller_line = int(cfg.get("callerLine", 0))
                caller_col = int(cfg.get("callerCol", 5))
                calls = [{
                    "from": make_item(cfg.get("callerName", "Caller"), caller_uri, caller_line, caller_col, caller_col + 6, detail="Demo", token="caller"),
                    "fromRanges": [{"start": {"line": caller_line, "character": caller_col}, "end": {"line": caller_line, "character": caller_col + 6}}]
                }]
                if cfg.get("includeSelfRecursion", False):
                    calls.append({
                        "from": item,
                        "fromRanges": [item["selectionRange"]]
                    })
                send(id=req_id, result=calls)
            elif method == "callHierarchy/outgoingCalls":
                item = message["params"]["item"]
                callee_uri = cfg.get("calleeUri", item["uri"])
                callee_line = int(cfg.get("calleeLine", 2))
                callee_col = int(cfg.get("calleeCol", 5))
                calls = [{
                    "to": make_item(cfg.get("calleeName", "Callee"), callee_uri, callee_line, callee_col, callee_col + 6, detail="Demo", token="callee"),
                    "fromRanges": [{"start": {"line": item["selectionRange"]["start"]["line"], "character": 0}, "end": {"line": item["selectionRange"]["start"]["line"], "character": 6}}]
                }]
                send(id=req_id, result=calls)
            elif method == "shutdown":
                send(id=req_id, result=None)
            elif method == "exit":
                sys.exit(0)
        """;

    public DirectoryInfo Root { get; }
    public string ExecutablePath { get; }
    public string ConfigPath { get; }
    public string LogPath { get; }

    private FakeCallHierarchyLspFixture(DirectoryInfo root, string executablePath, string configPath, string logPath)
    {
        Root = root;
        ExecutablePath = executablePath;
        ConfigPath = configPath;
        LogPath = logPath;
    }

    public static async Task<FakeCallHierarchyLspFixture> CreateAsync(Dictionary<string, object>? initialConfig = null)
    {
        var python = await ResolvePythonAsync().ConfigureAwait(false);
        var root = Directory.CreateTempSubdirectory("codeview-fake-ch-lsp-");
        var scriptPath = Path.Combine(root.FullName, "server.py");
        var configPath = Path.Combine(root.FullName, "config.json");
        var logPath = Path.Combine(root.FullName, "server.log");
        await File.WriteAllTextAsync(scriptPath, ServerScript).ConfigureAwait(false);
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(initialConfig ?? new Dictionary<string, object>())).ConfigureAwait(false);

        string launcherPath;
        if (OperatingSystem.IsWindows())
        {
            launcherPath = Path.Combine(root.FullName, "fake-lsp.cmd");
            await File.WriteAllTextAsync(launcherPath, $"@echo off\r\n\"{python}\" \"{scriptPath}\" %*\r\n").ConfigureAwait(false);
        }
        else
        {
            launcherPath = Path.Combine(root.FullName, "fake-lsp.sh");
            await File.WriteAllTextAsync(launcherPath, $"#!/bin/sh\nexec \"{python}\" \"{scriptPath}\" \"$@\"\n").ConfigureAwait(false);
            File.SetUnixFileMode(launcherPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        return new FakeCallHierarchyLspFixture(root, launcherPath, configPath, logPath);
    }

    public async Task UpdateConfigAsync(Dictionary<string, object> config) =>
        await File.WriteAllTextAsync(ConfigPath, JsonSerializer.Serialize(config)).ConfigureAwait(false);

    public string[] ReadLoggedMethods() =>
        File.Exists(LogPath) ? File.ReadAllLines(LogPath) : [];

    public void Dispose()
    {
        try { Root.Delete(recursive: true); }
        catch { }
    }

    private static async Task<string> ResolvePythonAsync()
    {
        var options = new ProcessStartInfo(OperatingSystem.IsWindows() ? "py" : "python3")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        if (OperatingSystem.IsWindows()) options.ArgumentList.Add("-3");
        options.ArgumentList.Add("-c");
        options.ArgumentList.Add("import sys; print(sys.executable)");
        using var launcher = Process.Start(options)!;
        var python = (await launcher.StandardOutput.ReadToEndAsync().ConfigureAwait(false)).Trim();
        await launcher.WaitForExitAsync().ConfigureAwait(false);
        Assert.That(launcher.ExitCode, Is.Zero);
        return python;
    }
}
