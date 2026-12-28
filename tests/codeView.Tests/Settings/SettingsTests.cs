using System.Text;
using CodeView.Settings;

namespace CodeView.Tests.Settings;

public sealed class SettingsTests
{
    private static SettingsValidation Validate(string json) => SettingsValidator.Validate(Encoding.UTF8.GetBytes(json));

    [TestCase("{}")]
    [TestCase("{\"schemaVersion\":1}")]
    public void MissingNamesUseDefaults(string json)
    {
        var result = Validate(json);
        Assert.That(result.IsValid, Is.True);
        Assert.That(result.Snapshot.ExcludedDirectoryNames, Is.EqualTo(new[] { ".git", "bin", "obj", "node_modules" }));
    }

    [Test]
    public void ExplicitEmptyNamesAndExactDuplicatesArePreservedCorrectly()
    {
        Assert.That(Validate("{\"excludedDirectoryNames\":[]}").Snapshot.ExcludedDirectoryNames, Is.Empty);
        var result = Validate("{\"excludedDirectoryNames\":[\"bin\",\"bin\",\"Bin\",\"日本語\"]}");
        Assert.That(result.IsValid, Is.True);
        Assert.That(result.Snapshot.ExcludedDirectoryNames, Is.EqualTo(new[] { "bin", "Bin", "日本語" }));
    }

    [TestCase("{")]
    [TestCase("null")]
    [TestCase("[]")]
    [TestCase("{\"schemaVersion\":2}")]
    [TestCase("{\"schemaVersion\":\"1\"}")]
    [TestCase("{\"schemaVersion\":1,\"schemaVersion\":1}")]
    [TestCase("{\"excludedDirectoryNames\":null}")]
    [TestCase("{\"excludedDirectoryNames\":[1]}")]
    [TestCase("{\"excludedDirectoryNames\":[\"../src\"]}")]
    [TestCase("{\"excludedDirectoryNames\":[\"*.tmp\"]}")]
    [TestCase("{\"excludedDirectoryNames\":[\"\"]}")]
    public void InvalidSettingsReturnDefaultsWithoutSavePermission(string json)
    {
        var result = Validate(json);
        Assert.That(result.IsValid, Is.False);
        Assert.That(result.CanSave, Is.False);
        Assert.That(result.Snapshot, Is.SameAs(SettingsSnapshot.Default));
    }

    [Test]
    public void UnknownPropertiesCanBeReadButNotResaved()
    {
        var result = Validate("{\"future\":42}");
        Assert.That(result.IsValid, Is.True);
        Assert.That(result.CanSave, Is.False);
    }

    [Test]
    public void BoundsIncludeExactByteAndScalarLimits()
    {
        var exact = Encoding.UTF8.GetBytes("{}" + new string(' ', SettingsValidator.MaxBytes - 2));
        Assert.That(SettingsValidator.Validate(exact).IsValid, Is.True);
        Assert.That(SettingsValidator.Validate(exact.Concat(new byte[] { 32 }).ToArray()).IsValid, Is.False);
        var name = string.Concat(Enumerable.Repeat("😀", 255));
        Assert.That(Validate($"{{\"excludedDirectoryNames\":[\"{name}\"]}}").IsValid, Is.True);
        Assert.That(Validate($"{{\"excludedDirectoryNames\":[\"{name}a\"]}}").IsValid, Is.False);
        var names = Enumerable.Range(0, 256).Select(i => $"\"dir{i}\"");
        Assert.That(Validate("{\"excludedDirectoryNames\":[" + string.Join(',', names) + "]}").IsValid, Is.True);
        Assert.That(Validate("{\"excludedDirectoryNames\":[" + string.Join(',', names) + ",\"extra\"]}").IsValid, Is.False);
    }

    [Test]
    public void Utf8BomIsAcceptedAndInvalidUtf8IsRejected()
    {
        Assert.That(SettingsValidator.Validate(new byte[] { 0xef, 0xbb, 0xbf, 123, 125 }).IsValid, Is.True);
        Assert.That(SettingsValidator.Validate(new byte[] { 123, 34, 0xff, 34, 58, 49, 125 }).IsValid, Is.False);
    }

    [Test]
    public void SnapshotDoesNotShareMutableInput()
    {
        var names = new[] { "bin" };
        var settings = new SettingsSnapshot(names);
        names[0] = "changed";
        Assert.That(settings.ExcludedDirectoryNames[0], Is.EqualTo("bin"));
    }

    [TestCase("{}", "Prompt")]
    [TestCase("{\"schemaVersion\":1}", "Prompt")]
    [TestCase("{\"sessionRestoreMode\":\"prompt\"}", "Prompt")]
    [TestCase("{\"sessionRestoreMode\":\"auto\"}", "Auto")]
    [TestCase("{\"sessionRestoreMode\":\"off\"}", "Off")]
    public void SessionRestoreModeParsesValidValuesAndDefaultsToPrompt(string json, string expectedName)
    {
        var expected = Enum.Parse<SessionRestoreMode>(expectedName);
        var result = Validate(json);
        Assert.That(result.IsValid, Is.True);
        Assert.That(result.CanSave, Is.True);
        Assert.That(result.Snapshot.SessionRestoreMode, Is.EqualTo(expected));
    }

    [TestCase("{\"sessionRestoreMode\":123}")]
    [TestCase("{\"sessionRestoreMode\":null}")]
    [TestCase("{\"sessionRestoreMode\":\"Auto\"}")]
    [TestCase("{\"sessionRestoreMode\":\"invalid\"}")]
    public void InvalidSessionRestoreModeFallsBackToDefaultWithoutSavePermission(string json)
    {
        var result = Validate(json);
        Assert.That(result.IsValid, Is.False);
        Assert.That(result.CanSave, Is.False);
        Assert.That(result.Snapshot.SessionRestoreMode, Is.EqualTo(SessionRestoreMode.Prompt));
    }

    [Test]
    public async Task SettingsStoreOmitsPromptAndPersistsAutoAndOff()
    {
        var temp = Path.Combine(Path.GetTempPath(), "codeview-settings-mode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var locations = new SettingsLocations(
                Path.Combine(temp, "portable.json"),
                Path.Combine(temp, "user.json"));
            var store = new SettingsStore(locations);
            var loaded = await store.LoadAsync(CancellationToken.None);

            var savedAuto = await store.SaveAsync(
                loaded,
                new SettingsSnapshot(loaded.Snapshot.ExcludedDirectoryNames, sessionRestoreMode: SessionRestoreMode.Auto),
                [],
                CancellationToken.None);
            Assert.That(savedAuto.Status, Is.EqualTo(CodeView.Contracts.OperationStatus.Success));
            Assert.That(await File.ReadAllTextAsync(locations.UserFile), Does.Contain("\"sessionRestoreMode\": \"auto\""));

            var savedPrompt = await store.SaveAsync(
                savedAuto.Value,
                new SettingsSnapshot(loaded.Snapshot.ExcludedDirectoryNames, sessionRestoreMode: SessionRestoreMode.Prompt),
                [],
                CancellationToken.None);
            Assert.That(savedPrompt.Status, Is.EqualTo(CodeView.Contracts.OperationStatus.Success));
            Assert.That(await File.ReadAllTextAsync(locations.UserFile), Does.Not.Contain("sessionRestoreMode"));

            var savedOff = await store.SaveAsync(
                savedPrompt.Value,
                new SettingsSnapshot(loaded.Snapshot.ExcludedDirectoryNames, sessionRestoreMode: SessionRestoreMode.Off),
                [],
                CancellationToken.None);
            Assert.That(savedOff.Status, Is.EqualTo(CodeView.Contracts.OperationStatus.Success));
            Assert.That(await File.ReadAllTextAsync(locations.UserFile), Does.Contain("\"sessionRestoreMode\": \"off\""));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }
}
