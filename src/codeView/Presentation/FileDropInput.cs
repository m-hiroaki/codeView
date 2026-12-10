using Avalonia.Input;
using Avalonia.Platform.Storage;
using CodeView.Contracts;
using CodeView.Operations;

namespace CodeView.Presentation;

/// <summary>Extracts paths during the drop callback; never retains native transfer/storage objects.</summary>
internal static class FileDropInput
{
    public static bool CanOfferCopy(IDataTransfer data, DragDropEffects allowedEffects)
    {
        ArgumentNullException.ThrowIfNull(data);
        if ((allowedEffects & DragDropEffects.Copy) == 0 || !data.Contains(DataFormat.File))
            return false;

        var fileCount = 0;
        foreach (var item in data.Items)
        {
            if (!item.Contains(DataFormat.File)) continue;
            if (++fileCount > StartupOpenQueue.MaxPaths) return false;
        }
        return fileCount > 0;
    }

    public static OperationResult<IReadOnlyList<string>> Read(IDataTransfer data)
    {
        ArgumentNullException.ThrowIfNull(data);
        // Native OS drops (e.g. Windows Explorer) can append non-file metadata items alongside files.
        // Inspect only items carrying DataFormat.File while rejecting malformed file entries atomically.
        var fileItems = new List<IDataTransferItem>();
        foreach (var item in data.Items)
        {
            if (!item.Contains(DataFormat.File)) continue;
            if (fileItems.Count == StartupOpenQueue.MaxPaths) return Fail(ErrorCode.QueueFull);
            fileItems.Add(item);
        }
        if (fileItems.Count == 0) return Fail(ErrorCode.InvalidPath);
        return ReadPaths(fileItems, item => item.TryGetFile());
    }

    internal static OperationResult<IReadOnlyList<string>> ReadPaths<T>(IReadOnlyList<T> items, Func<T, IStorageItem?> getItem)
    {
        if (items.Count > StartupOpenQueue.MaxPaths) return Fail(ErrorCode.QueueFull);
        if (items.Count == 0) return Fail(ErrorCode.InvalidPath);
        var paths = new List<string>(items.Count);
        var chars = 0L;
        foreach (var item in items)
        {
            var path = getItem(item)?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return Fail(ErrorCode.InvalidPath);
            chars += path.Length;
            if (chars > StartupOpenQueue.MaxPathChars) return Fail(ErrorCode.QueueFull);
            paths.Add(path);
        }
        return OperationResult<IReadOnlyList<string>>.Success(paths.AsReadOnly());
    }

    private static OperationResult<IReadOnlyList<string>> Fail(ErrorCode code) =>
        OperationResult<IReadOnlyList<string>>.Failure(new(code));
}
