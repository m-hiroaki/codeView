using TextMateSharp.Grammars;
using TextMateSharp.Internal.Types;
using TextMateSharp.Registry;
using TextMateSharp.Themes;

namespace CodeView.Documents;

/// <summary>Offline grammar candidate. Construction and unsupported paths do not initialize assets.</summary>
internal sealed class BundledGrammars(bool lightTheme = false) : IRegistryOptions
{
    private readonly Lazy<RegistryOptions> _options = new(() =>
        new RegistryOptions(lightTheme ? ThemeName.LightPlus : ThemeName.DarkPlus));

    internal bool IsLightTheme { get; } = lightTheme;
    internal bool IsInitialized => _options.IsValueCreated;

    internal static string? ScopeForPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cs" => "source.cs",
            ".c" or ".i" => "source.c",
            ".h" or ".ii" or ".cc" or ".cp" or ".cpp" or ".cxx" or ".c++" or ".hh" or ".hpp"
                or ".hxx" or ".h++" or ".ipp" or ".inl" or ".tpp" or ".ixx" or ".cppm" => "source.cpp",
            ".json" => "source.json",
            ".xml" or ".config" or ".csproj" or ".props" or ".targets" or ".xaml" => "text.xml",
            ".md" or ".markdown" => "text.html.markdown",
            _ => null
        };
    }

    // Only embedded package assets are used; no local source paths or network locator are configured.
    public IRawGrammar? GetGrammar(string scopeName) => _options.Value.GetGrammar(scopeName);
    public IRawTheme? GetTheme(string scopeName) => _options.Value.GetTheme(scopeName);
    public ICollection<string>? GetInjections(string scopeName) => _options.Value.GetInjections(scopeName);
    public IRawTheme GetDefaultTheme() => _options.Value.GetDefaultTheme();
}
