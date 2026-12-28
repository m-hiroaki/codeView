using System.Collections.ObjectModel;

namespace CodeView.Settings;

internal enum AppTheme
{
    Dark,
    Light
}

internal enum SessionRestoreMode
{
    Prompt = 0,
    Auto = 1,
    Off = 2
}

internal sealed class SettingsSnapshot
{
    public static SettingsSnapshot Default { get; } = new([".git", "bin", "obj", "node_modules"]);
    public int SchemaVersion => 1;
    public ReadOnlyCollection<string> ExcludedDirectoryNames { get; }
    public bool StickyScrollEnabled { get; }
    public AppTheme Theme { get; }
    public SessionRestoreMode SessionRestoreMode { get; }

    internal SettingsSnapshot(IEnumerable<string> excludedDirectoryNames, bool stickyScrollEnabled = true,
        AppTheme theme = AppTheme.Dark, SessionRestoreMode sessionRestoreMode = SessionRestoreMode.Prompt)
    {
        ExcludedDirectoryNames = Array.AsReadOnly(excludedDirectoryNames.ToArray());
        StickyScrollEnabled = stickyScrollEnabled;
        Theme = theme;
        SessionRestoreMode = sessionRestoreMode;
    }
}
