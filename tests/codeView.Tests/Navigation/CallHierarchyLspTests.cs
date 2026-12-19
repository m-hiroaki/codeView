using System.Diagnostics;
using System.Text.Json;
using CodeView.Navigation;
using CodeView.Navigation.CallHierarchy;

namespace CodeView.Tests.Navigation;

internal sealed class CallHierarchyLspTests
{
    [Test]
    public async Task NegotiatesCallHierarchyCapabilityAndPreservesOpaqueData()
    {
        using var fixture = await CallHierarchyServerFixture.CreateAsync();
        await using var server = fixture.Session();

        var gen1 = 0L;
        var incoming = await server.UseAsync(async (transport, ct) =>
        {
            Assert.That(server.SupportsCallHierarchy, Is.True);
            gen1 = server.SessionGeneration;

            var prepared = await CallHierarchyLspQuery.PrepareAsync(
                transport, "file:///repo/main.cpp", new LspPosition(1, 4), null, ct);
            Assert.That(prepared.ValueKind, Is.EqualTo(JsonValueKind.Array));
            var item = prepared[0];
            return await CallHierarchyLspQuery.GetIncomingCallsAsync(transport, item, ct);
        }, CancellationToken.None);

        Assert.That(gen1, Is.EqualTo(1));
        Assert.That(incoming.GetArrayLength(), Is.EqualTo(1));
        // Server echoes back opaque data token in caller name to prove verbatim forwarding
        Assert.That(incoming[0].GetProperty("from").GetProperty("name").GetString(), Does.Contain("opaque-token-42"));
    }

    [Test]
    public async Task OversizedCallHierarchyFrameDrainsWithoutKillingTransport()
    {
        using var fixture = await CallHierarchyServerFixture.CreateAsync();
        await using var server = fixture.Session();

        var pidBefore = await server.UseAsync((t, ct) => t.RequestAsync("pid", null, ct), CancellationToken.None);

        // Server returns a 9 MiB JSON frame (> 8 MiB CallHierarchyLimits.MaxResponseBytes, <= 32 MiB MaximumMessageBytes)
        Assert.ThrowsAsync<LspMessageTooLargeException>(async () =>
            await server.UseAsync((t, ct) =>
                t.RequestAsync("huge_9mb", null, ct, CallHierarchyLimits.MaxResponseBytes), CancellationToken.None));

        // Transport MUST remain alive with the SAME process PID!
        var pidAfter = await server.UseAsync((t, ct) => t.RequestAsync("pid", null, ct), CancellationToken.None);
        Assert.That(pidAfter.GetInt32(), Is.EqualTo(pidBefore.GetInt32()));
    }

    [Test]
    public async Task CancelledCallHierarchySendsCancelRequestBeforeNextF12RequestWithoutKillingServer()
    {
        using var fixture = await CallHierarchyServerFixture.CreateAsync();
        await using var server = fixture.Session();

        var pidBefore = (await server.UseAsync((t, ct) => t.RequestAsync("pid", null, ct), CancellationToken.None)).GetInt32();

        using var cts = new CancellationTokenSource();
        var delayedTask = server.UseAsync((t, ct) =>
            t.RequestAsync("hold_call_hierarchy", null, ct, CallHierarchyLimits.MaxResponseBytes), cts.Token);

        await WaitForLogAsync(fixture.Log, "hold_call_hierarchy");
        cts.Cancel();

        Assert.CatchAsync<OperationCanceledException>(async () => await delayedTask);

        // Immediately issue a simulated F12 definition request on the same session
        var pidAfter = (await server.UseAsync((t, ct) => t.RequestAsync("textDocument/definition", null, ct), CancellationToken.None)).GetInt32();
        Assert.That(pidAfter, Is.EqualTo(pidBefore));

        var lines = File.ReadAllLines(fixture.Log);
        var cancelIndex = Array.IndexOf(lines, "$/cancelRequest");
        var defIndex = Array.IndexOf(lines, "textDocument/definition");
        Assert.That(cancelIndex, Is.GreaterThanOrEqualTo(0));
        Assert.That(defIndex, Is.GreaterThan(cancelIndex), "$/cancelRequest must arrive before textDocument/definition");
    }

    private static async Task WaitForLogAsync(string path, string line)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ContainsLine()) await Task.Delay(10, timeout.Token);

        bool ContainsLine()
        {
            if (!File.Exists(path)) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } entry)
                if (entry == line) return true;
            return false;
        }
    }

    private sealed class CallHierarchyServerFixture(DirectoryInfo root, string python) : IDisposable
    {
        private const string ServerScript = """
            import json, os, sys

            def send(**message):
                data = json.dumps(dict(jsonrpc="2.0", **message)).encode()
                sys.stdout.buffer.write(f"Content-Length: {len(data)}\r\n\r\n".encode() + data)
                sys.stdout.buffer.flush()

            pending_hold = None
            while (header := sys.stdin.buffer.readline()):
                assert header.startswith(b"Content-Length: ")
                assert sys.stdin.buffer.readline() == b"\r\n"
                message = json.loads(sys.stdin.buffer.read(int(header.split(b":")[1])))
                method = message.get("method")
                req_id = message.get("id")
                with open("server.log", "a", encoding="utf-8") as log:
                    log.write(str(method) + "\n")
                if method == "initialize":
                    has_cap = bool(message.get("params", {}).get("capabilities", {}).get("textDocument", {}).get("callHierarchy"))
                    send(id=req_id, result={"capabilities": {"positionEncoding": "utf-16", "callHierarchyProvider": has_cap}})
                elif method == "pid":
                    send(id=req_id, result=os.getpid())
                elif method == "textDocument/prepareCallHierarchy":
                    send(id=req_id, result=[{
                        "name": "Target()",
                        "kind": 12,
                        "uri": message["params"]["textDocument"]["uri"],
                        "range": {"start": {"line": 1, "character": 0}, "end": {"line": 5, "character": 1}},
                        "selectionRange": {"start": {"line": 1, "character": 4}, "end": {"line": 1, "character": 10}},
                        "data": {"token": "opaque-token-42"}
                    }])
                elif method == "callHierarchy/incomingCalls":
                    token = message["params"]["item"].get("data", {}).get("token", "missing")
                    send(id=req_id, result=[{
                        "from": {
                            "name": f"Caller_{token}",
                            "kind": 12,
                            "uri": "file:///repo/caller.cpp",
                            "range": {"start": {"line": 0, "character": 0}, "end": {"line": 3, "character": 1}},
                            "selectionRange": {"start": {"line": 0, "character": 4}, "end": {"line": 0, "character": 10}}
                        },
                        "fromRanges": [{"start": {"line": 2, "character": 4}, "end": {"line": 2, "character": 10}}]
                    }])
                elif method == "huge_9mb":
                    payload = "x" * (9 * 1024 * 1024)
                    send(id=req_id, result=payload)
                elif method == "hold_call_hierarchy":
                    pending_hold = req_id
                elif method == "$/cancelRequest" and pending_hold is not None:
                    send(id=pending_hold, error={"code": -32800, "message": "RequestCancelled"})
                    pending_hold = None
                elif method == "textDocument/definition":
                    send(id=req_id, result=os.getpid())
                elif method == "shutdown":
                    send(id=req_id, result=None)
                elif method == "exit":
                    sys.exit(0)
            """;

        public DirectoryInfo Root { get; } = root;
        public string Log => Path.Combine(Root.FullName, "server.log");

        public static async Task<CallHierarchyServerFixture> CreateAsync()
        {
            var options = new ProcessStartInfo(OperatingSystem.IsWindows() ? "py" : "python3")
            {
                UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
            };
            if (OperatingSystem.IsWindows()) options.ArgumentList.Add("-3");
            options.ArgumentList.Add("-c");
            options.ArgumentList.Add("import sys; print(sys.executable)");
            using var launcher = Process.Start(options)!;
            var python = (await launcher.StandardOutput.ReadToEndAsync()).Trim();
            await launcher.WaitForExitAsync();
            Assert.That(launcher.ExitCode, Is.Zero);
            var root = Directory.CreateTempSubdirectory("codeview-ch-lsp-test-");
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "server.py"), ServerScript);
            return new(root, python);
        }

        public LanguageServerSession Session() =>
            new(python, [Path.Combine(Root.FullName, "server.py")], Root.FullName, (_, _) => { });

        public void Dispose() => Root.Delete(recursive: true);
    }
}
