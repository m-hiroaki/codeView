using System.Globalization;
using System.Text.RegularExpressions;
using CodeView.Presentation;
using CodeView.Resources;
using CodeView.Search;

namespace CodeView.Tests.Presentation;

internal sealed class UiStringsTests
{
    [TestCase("ja-JP")]
    [TestCase("en-US")]
    public void MenuLabelUsesJapaneseForSupportedAndUnsupportedUiCultures(string culture)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.That(UiStrings.OpenFileMenu, Is.EqualTo("ファイルを開く…"));
            Assert.That(new UiTextExtension(nameof(UiStrings.OpenFileMenu)).ProvideValue(), Is.EqualTo(UiStrings.OpenFileMenu));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Test]
    public void MissingXamlKeyReportsTheKey()
    {
        var extension = new UiTextExtension("MissingTestKey");
        Assert.That(extension.ProvideValue, Throws.InvalidOperationException.With.Message.Contains("MissingTestKey"));
    }

    [Test]
    [SetCulture("ja-JP")]
    public void RegexHelpFormatsBothLimits()
    {
        Assert.That(SearchMessages.RegexLimits, Is.EqualTo(
            "行ごとに照合します。1,048,576 UTF-16単位を超える行は未評価です。"
            + "照合がタイムアウト（100 ms）すると検索を中断します。"));
    }

    [Test]
    [SetCulture("ja-JP")]
    public void InvalidQueryReportsTheFirstLengthBeyondTheLimit()
    {
        var query = new string('a', SearchLimits.QueryChars + 1);
        Assert.That(SearchMessages.InvalidQuery(query, default),
            Is.EqualTo("検索語が長すぎます。上限は 16,384 UTF-16単位です。"));
    }

    [TestCase("ja-JP")]
    [TestCase("en-US")]
    public void WelcomeScreenResourcesResolveInSupportedAndFallbackCultures(string culture)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.That(UiStrings.WelcomeDropHint, Is.EqualTo("ドラッグ＆ドロップで直接開く"));
            Assert.That(UiStrings.EmptyWorkspaceHint, Is.EqualTo("左のファイルツリーから選択、またはドラッグ＆ドロップで開く"));
            Assert.That(UiStrings.WelcomeRecentEmpty, Is.EqualTo("最近開いたフォルダやファイルはここに表示されます。"));
            Assert.That(new UiTextExtension(nameof(UiStrings.WelcomeDropHint)).ProvideValue(), Is.EqualTo(UiStrings.WelcomeDropHint));
            Assert.That(new UiTextExtension(nameof(UiStrings.EmptyWorkspaceHint)).ProvideValue(), Is.EqualTo(UiStrings.EmptyWorkspaceHint));
            Assert.That(new UiTextExtension(nameof(UiStrings.WelcomeRecentEmpty)).ProvideValue(), Is.EqualTo(UiStrings.WelcomeRecentEmpty));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Test]
    public void AllXamlUiTextResourcesResolveWithoutError()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "codeView.slnx")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null);

        var presentationDir = Path.Combine(dir!.FullName, "src", "codeView");
        var axamlFiles = Directory.GetFiles(presentationDir, "*.axaml", SearchOption.AllDirectories);
        Assert.That(axamlFiles, Is.Not.Empty);

        var pattern = new Regex(@"\{resources:UiText\s+([A-Za-z0-9_]+)\}", RegexOptions.Compiled);
        var checkedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in axamlFiles)
        {
            var text = File.ReadAllText(file);
            foreach (Match match in pattern.Matches(text))
            {
                var key = match.Groups[1].Value;
                if (!checkedKeys.Add(key))
                    continue;

                var value = new UiTextExtension(key).ProvideValue() as string;
                Assert.That(value, Is.Not.Null.And.Not.Empty, $"UiText key '{key}' in {Path.GetFileName(file)} resolved empty.");
            }
        }

        Assert.That(checkedKeys, Is.Not.Empty);
    }
}
