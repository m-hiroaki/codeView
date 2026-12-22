using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CodeView.Diagnostics;

namespace CodeView.Navigation;

internal enum SemanticLanguage { CSharp, Cpp }

/// <summary>Owns one local language server for one workspace and configuration.</summary>
internal sealed class LanguageServerSession(
    string executable, IReadOnlyList<string> arguments, string workspace,
    Action<string, JsonElement> notify, Action<Utf8JsonWriter>? initializationOptions = null,
    Func<LspTransport, CancellationToken, Task>? afterInitialized = null,
    TimeSpan? requestTimeout = null,
    string serverLabel = "lsp",
    Action? onReset = null) : IAsyncDisposable
{
    private const int MaxStderrLinesPerSession = 200;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly CancellationTokenSource _closing = new();
    private Process? _process;
    private LspTransport? _transport;
    private Task? _drain;
    private int _version;
    private string? _openDocument;
    private long _openRevision;

    internal string PositionEncoding { get; private set; } = "utf-16";
    internal bool SupportsCallHierarchy { get; private set; }
    internal long SessionGeneration { get; private set; }
    internal int DocumentVersion => _version;
#if CODEVIEW_PERFORMANCE_PROBE || CODEVIEW_SEMANTIC_PROBE
    internal int? ProcessId => _process is { HasExited: false } process ? process.Id : null;
#endif

    internal async Task RestartAsync(CancellationToken ct)
    {
        AppLog.Info("LSP.Lifecycle", $"restart requested server={serverLabel}");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
        await _gate.WaitAsync(deadline.Token).ConfigureAwait(false);
        try { await StopAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    internal async Task<T> UseAsync<T>(Func<LspTransport, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        var effectiveTimeout = requestTimeout ?? TimeSpan.FromSeconds(45);
        var watch = AppLog.IsEnabled(LogLevels.Warn) || AppLog.IsEnabled(LogLevels.Error) ? Stopwatch.StartNew() : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
        deadline.CancelAfter(effectiveTimeout);
        var token = deadline.Token;
        try
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_transport is null || _transport.IsClosed || _process?.HasExited != false)
                {
                    if (_process is { HasExited: true } exited)
                    {
                        var exitCode = TryReadExitCode(exited);
                        AppLog.Warn("LSP.Lifecycle", $"server exited unexpectedly server={serverLabel} exitCode={exitCode}");
                    }
                    await StopAsync().ConfigureAwait(false);
                    await StartAsync(token).ConfigureAwait(false);
                }
                try
                {
                    return await action(_transport!, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_closing.IsCancellationRequested)
                {
                    AppLog.Error("LSP.Lifecycle", $"request timed out server={serverLabel} elapsedMs={watch?.ElapsedMilliseconds ?? 0} timeoutMs={(int)effectiveTimeout.TotalMilliseconds}; forcing stop");
                    await StopAsync(force: true).ConfigureAwait(false);
                    throw;
                }
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_closing.IsCancellationRequested)
        {
            AppLog.Error("LSP.Lifecycle", $"request deadline exceeded server={serverLabel} elapsedMs={watch?.ElapsedMilliseconds ?? 0} timeoutMs={(int)effectiveTimeout.TotalMilliseconds}");
            throw new TimeoutException("言語サーバーの応答がタイムアウトしました。");
        }
    }

    // Called only from inside UseAsync. Reopening supports both incremental and full-sync servers.
    internal async Task SynchronizeAsync(LspTransport transport, string uri, string languageId, long revision,
        string text, CancellationToken ct)
    {
        if (_openDocument == uri && _openRevision == revision) return;
        if (_openDocument is { } previous)
        {
            await transport.SendNotificationAsync("textDocument/didClose", writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartObject("textDocument");
                writer.WriteString("uri", previous);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }, ct).ConfigureAwait(false);
            _openDocument = null;
        }
        await transport.SendNotificationAsync("textDocument/didOpen", writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("textDocument");
            writer.WriteString("uri", uri);
            writer.WriteString("languageId", languageId);
            writer.WriteNumber("version", checked(++_version));
            writer.WriteString("text", text);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, ct).ConfigureAwait(false);
        _openDocument = uri;
        _openRevision = revision;
    }

    private async Task StartAsync(CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
        {
            AppLog.Error("LSP.Lifecycle", $"executable missing server={serverLabel} executable=\"{LogSanitizer.SanitizeSingleLine(executable)}\"");
            throw new IOException("言語サーバーの実行ファイルを指定してください。");
        }

        var watch = AppLog.IsEnabled(LogLevels.Info) || AppLog.IsEnabled(LogLevels.Error) ? Stopwatch.StartNew() : null;
        var options = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) options.ArgumentList.Add(argument);
        _process = Process.Start(options);
        if (_process is null)
        {
            AppLog.Error("LSP.Lifecycle", $"process start returned null server={serverLabel} executable=\"{LogSanitizer.SanitizeSingleLine(executable)}\"");
            throw new IOException("言語サーバーを起動できませんでした。");
        }

        var pid = _process.Id;
        _drain = AppLog.IsEnabled(LogLevels.Warn)
            ? DrainStderrToLogAsync(_process.StandardError, serverLabel, pid)
            : _process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            _transport = new(_process.StandardOutput.BaseStream, _process.StandardInput.BaseStream, notify, Respond, serverLabel);
            var result = await _transport.RequestAsync("initialize", WriteInitialization, ct).ConfigureAwait(false);
            if (!result.TryGetProperty("capabilities", out var capabilities))
                throw new InvalidDataException("言語サーバーの機能情報がありません。");
            PositionEncoding = capabilities.TryGetProperty("positionEncoding", out var encoding) ? encoding.GetString() ?? "utf-16" : "utf-16";
            if (PositionEncoding is not ("utf-8" or "utf-16" or "utf-32"))
                throw new InvalidDataException("言語サーバーの位置エンコーディングに対応していません。");
            SupportsCallHierarchy = capabilities.TryGetProperty("callHierarchyProvider", out var callHierarchy)
                && callHierarchy.ValueKind is JsonValueKind.True or JsonValueKind.Object;
            await _transport.SendNotificationAsync("initialized", WriteEmptyObject, ct).ConfigureAwait(false);
            if (afterInitialized is not null) await afterInitialized(_transport, ct).ConfigureAwait(false);
            SessionGeneration++;
            AppLog.Info("LSP.Lifecycle", $"started server={serverLabel} pid={pid} elapsedMs={watch?.ElapsedMilliseconds ?? 0} encoding={PositionEncoding} callHierarchy={SupportsCallHierarchy} args=\"{LogSanitizer.SanitizeSingleLine(string.Join(' ', arguments))}\"");
        }
        catch (Exception error)
        {
            AppLog.Error("LSP.Lifecycle", error, $"start/initialize failed server={serverLabel} pid={pid} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task DrainStderrToLogAsync(StreamReader reader, string label, int pid)
    {
        var buffer = new char[1024];
        var line = new StringBuilder(LogSanitizer.MaxExternalFieldChars);
        var lineCount = 0;
        var discardingLine = false;
        var limitNotified = false;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (read == 0)
                    break;

                if (limitNotified)
                    continue;

                for (var i = 0; i < read; i++)
                {
                    var ch = buffer[i];
                    if (ch is '\r' or '\n')
                    {
                        if (ch == '\r' && i + 1 < read && buffer[i + 1] == '\n')
                            i++;
                        if (line.Length > 0 || discardingLine)
                        {
                            EmitStderrLine(label, pid, line.ToString(), ref lineCount, ref limitNotified);
                            line.Clear();
                            discardingLine = false;
                            if (limitNotified)
                                break;
                        }
                        continue;
                    }

                    if (!discardingLine)
                    {
                        if (line.Length < LogSanitizer.MaxExternalFieldChars)
                            line.Append(ch);
                        else
                            discardingLine = true;
                    }
                }
            }

            if (!limitNotified && line.Length > 0)
                EmitStderrLine(label, pid, line.ToString(), ref lineCount, ref limitNotified);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    private static void EmitStderrLine(string label, int pid, string text, ref int lineCount, ref bool limitNotified)
    {
        lineCount++;
        if (lineCount <= MaxStderrLinesPerSession)
        {
            AppLog.Warn("LSP.Stderr", $"server={label} pid={pid} msg=\"{LogSanitizer.SanitizeSingleLine(text)}\"");
            return;
        }

        limitNotified = true;
        AppLog.Warn("LSP.Stderr", $"server={label} pid={pid} stderr limit reached ({MaxStderrLinesPerSession} lines); draining silently");
    }

    private static string TryReadExitCode(Process process)
    {
        try { return process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture); }
        catch (InvalidOperationException) { return "unknown"; }
    }

    private void WriteInitialization(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("processId", Environment.ProcessId);
        writer.WriteString("rootUri", new Uri(workspace).AbsoluteUri);
        writer.WritePropertyName("workspaceFolders");
        WriteFolders(writer);
        writer.WriteStartObject("capabilities");
        writer.WriteStartObject("general");
        writer.WriteStartArray("positionEncodings");
        writer.WriteStringValue("utf-16");
        writer.WriteStringValue("utf-8");
        writer.WriteStringValue("utf-32");
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteStartObject("window");
        writer.WriteBoolean("workDoneProgress", true);
        writer.WriteEndObject();
        writer.WriteStartObject("workspace");
        writer.WriteBoolean("workspaceFolders", true);
        writer.WriteBoolean("configuration", true);
        writer.WriteBoolean("applyEdit", false);
        writer.WriteEndObject();
        writer.WriteStartObject("textDocument");
        writer.WriteStartObject("callHierarchy");
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        if (initializationOptions is not null)
        {
            writer.WritePropertyName("initializationOptions");
            initializationOptions(writer);
        }
        writer.WriteEndObject();
    }

    private void WriteFolders(Utf8JsonWriter writer)
    {
        writer.WriteStartArray();
        writer.WriteStartObject();
        writer.WriteString("uri", new Uri(workspace).AbsoluteUri);
        writer.WriteString("name", Path.GetFileName(workspace));
        writer.WriteEndObject();
        writer.WriteEndArray();
    }

    private Action<Utf8JsonWriter>? Respond(string method, JsonElement parameters) => method switch
    {
        "window/workDoneProgress/create" or "client/registerCapability" or "client/unregisterCapability"
            => static writer => writer.WriteNullValue(),
        "workspace/workspaceFolders" => WriteFolders,
        "workspace/configuration" => writer =>
        {
            writer.WriteStartArray();
            if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("items", out var items)
                && items.ValueKind == JsonValueKind.Array)
                foreach (var _ in items.EnumerateArray()) writer.WriteNullValue();
            writer.WriteEndArray();
        },
        "workspace/applyEdit" => static writer =>
        {
            writer.WriteStartObject();
            writer.WriteBoolean("applied", false);
            writer.WriteEndObject();
        },
        _ => null
    };

    private static void WriteEmptyObject(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteEndObject();
    }

    private async Task StopAsync(bool force = false)
    {
        var process = _process;
        if (process is null) return;
        var watch = AppLog.IsEnabled(LogLevels.Debug) || AppLog.IsEnabled(LogLevels.Warn) ? Stopwatch.StartNew() : null;
        var transport = _transport;
        var drain = _drain;
        _process = null;
        _transport = null;
        _drain = null;
        _openDocument = null;
        onReset?.Invoke();
        var killed = false;
        try
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (!force && transport is { IsClosed: false } && !process.HasExited)
            {
                try
                {
                    await transport.RequestAsync("shutdown", null, grace.Token).ConfigureAwait(false);
                    await transport.SendNotificationAsync("exit", null, grace.Token).ConfigureAwait(false);
                    await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or OperationCanceledException) { }
            }
            if (!process.HasExited)
            {
                killed = true;
                AppLog.Warn("LSP.Lifecycle", $"killing unresponsive server server={serverLabel} force={force}");
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                using var forcedExit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await process.WaitForExitAsync(forcedExit.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    AppLog.Error("LSP.Lifecycle", $"failed to terminate server within 5s server={serverLabel}");
                    throw new IOException("言語サーバーを終了できませんでした。");
                }
            }
            if (!killed)
                AppLog.Debug("LSP.Lifecycle", $"stopped server={serverLabel} elapsedMs={watch?.ElapsedMilliseconds ?? 0}");
        }
        finally
        {
            try
            {
                if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
                if (drain is not null)
                {
                    // A process descendant can inherit stderr even after the server exits.
                    process.StandardError.Dispose();
                    try { await drain.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                    catch (Exception error) when (error is IOException or ObjectDisposedException or TimeoutException) { }
                }
            }
            finally { process.Dispose(); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _closing.Cancel();
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await StopAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
}
