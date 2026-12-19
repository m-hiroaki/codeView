using System.Text.Json;

namespace CodeView.Navigation.CallHierarchy;

internal static class CallHierarchyLspQuery
{
    internal static Task<JsonElement> PrepareAsync(
        LspTransport transport,
        string uri,
        LspPosition position,
        JsonElement? projectContext,
        CancellationToken ct) =>
        transport.RequestAsync("textDocument/prepareCallHierarchy", writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("textDocument");
            writer.WriteString("uri", uri);
            if (projectContext is { } context)
            {
                writer.WritePropertyName("_vs_projectContext");
                context.WriteTo(writer);
            }
            writer.WriteEndObject();
            writer.WriteStartObject("position");
            writer.WriteNumber("line", position.Line);
            writer.WriteNumber("character", position.Character);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, ct, CallHierarchyLimits.MaxResponseBytes);

    internal static Task<JsonElement> GetIncomingCallsAsync(
        LspTransport transport,
        JsonElement rawItemJson,
        CancellationToken ct) =>
        transport.RequestAsync("callHierarchy/incomingCalls", writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("item");
            rawItemJson.WriteTo(writer);
            writer.WriteEndObject();
        }, ct, CallHierarchyLimits.MaxResponseBytes);

    internal static Task<JsonElement> GetOutgoingCallsAsync(
        LspTransport transport,
        JsonElement rawItemJson,
        CancellationToken ct) =>
        transport.RequestAsync("callHierarchy/outgoingCalls", writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("item");
            rawItemJson.WriteTo(writer);
            writer.WriteEndObject();
        }, ct, CallHierarchyLimits.MaxResponseBytes);

    internal sealed record ReadSourceTextResult(string Text, CodeView.Contracts.SourceStamp Stamp);

    internal static Task<ReadSourceTextResult?> ReadTextWithStampAsync(
        CodeView.Files.FileReader files,
        CodeView.Contracts.SourcePath path,
        CancellationToken ct,
        CodeView.Contracts.SourceStamp? expectedStamp = null,
        long maximumBytes = CallHierarchyLimits.MaxSourceFileBytes) =>
        Task.Run(() =>
        {
            var prepared = files.Prepare(path, CodeView.Files.EncodingChoice.Auto, ct, maximumBytes);
            if (prepared.Status != CodeView.Contracts.OperationStatus.Success)
                return null;
            using var text = prepared.Value;
            if (expectedStamp is { } expected && text.Stamp != expected)
                return null;
            var sb = new System.Text.StringBuilder((int)Math.Min(text.Stamp.LengthBytes, 1024 * 1024));
            var read = files.ReadChunks(text, chunk => sb.Append(chunk.Span), ct);
            if (read.Status != CodeView.Contracts.OperationStatus.Success)
                return null;
            return new ReadSourceTextResult(sb.ToString(), text.Stamp);
        }, ct);
}
