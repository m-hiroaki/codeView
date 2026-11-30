namespace CodeView.Resources;

internal sealed class UiTextExtension(string key)
{
    public string ProvideValue() => UiStrings.ResourceManager.GetString(key)
        ?? throw new InvalidOperationException($"Missing UI resource: {key}");
}
