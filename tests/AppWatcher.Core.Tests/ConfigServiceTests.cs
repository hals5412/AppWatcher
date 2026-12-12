using System.Text.Json;
using AppWatcher.Core;
using Xunit;

namespace AppWatcher.Core.Tests;

public sealed class ConfigServiceTests
{
    [Fact]
    public async Task SaveAndLoadRoundTripsConfiguration()
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);
        var id = Guid.NewGuid();

        var configuration = CreateConfiguration("RoundTrip", id);
        configuration.Global.EventRetentionDays = 123;
        configuration.Global.Language = UiLanguage.Japanese;

        await service.SaveAsync(configuration, TestContext.Current.CancellationToken);
        var loaded = await service.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ConfigurationSchema.CurrentVersion, loaded.SchemaVersion);
        Assert.Equal(123, loaded.Global.EventRetentionDays);
        Assert.Equal(UiLanguage.Japanese, loaded.Global.Language);

        var app = Assert.Single(loaded.Applications);
        Assert.Equal(id, app.Id);
        Assert.Equal("RoundTrip", app.Name);
        Assert.Equal(PrivilegeLevel.Administrator, app.Privilege);
        Assert.True(app.AttachExisting);
    }

    [Fact]
    public async Task SaveRotatesThreeBackupGenerations()
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);

        await service.SaveAsync(CreateConfiguration("First"), TestContext.Current.CancellationToken);
        await service.SaveAsync(CreateConfiguration("Second"), TestContext.Current.CancellationToken);
        await service.SaveAsync(CreateConfiguration("Third"), TestContext.Current.CancellationToken);
        await service.SaveAsync(CreateConfiguration("Fourth"), TestContext.Current.CancellationToken);

        Assert.Equal("Third", await ReadBackupNameAsync(temp.Path, 1));
        Assert.Equal("Second", await ReadBackupNameAsync(temp.Path, 2));
        Assert.Equal("First", await ReadBackupNameAsync(temp.Path, 3));
    }

    [Fact]
    public async Task LoadRecoversFromNewestReadableBackup()
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);

        await service.SaveAsync(CreateConfiguration("KnownGood"), TestContext.Current.CancellationToken);
        await service.SaveAsync(CreateConfiguration("Current"), TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "config.json"),
            "{ definitely-not-json",
            TestContext.Current.CancellationToken);

        var recovered = await service.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal("KnownGood", Assert.Single(recovered.Applications).Name);

        var fallbackLog = Path.Combine(temp.Path, "appwatcher-fallback.log");
        Assert.True(File.Exists(fallbackLog));
        var log = await File.ReadAllTextAsync(fallbackLog, TestContext.Current.CancellationToken);
        Assert.Contains("ConfigurationRecovery", log);
        Assert.Contains("config.backup-1.json", log);
    }

    [Fact]
    public async Task FirstLoadCreatesDefaultConfiguration()
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);

        var loaded = await service.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ConfigurationSchema.CurrentVersion, loaded.SchemaVersion);
        Assert.Empty(loaded.Applications);
        Assert.True(File.Exists(Path.Combine(temp.Path, "config.json")));
    }

    [Fact]
    public void ValidationRejectsMissingNameAndExecutable()
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);

        var result = service.Validate(new ApplicationDefinition());

        Assert.False(result.Success);
        Assert.True(result.Messages.Count >= 2);
    }

    [Fact]
    public void ValidationAcceptsExistingExecutableAndWorkingDirectory()
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);
        var executable = Environment.ProcessPath;

        Assert.False(string.IsNullOrWhiteSpace(executable));
        Assert.True(File.Exists(executable));

        var definition = new ApplicationDefinition
        {
            Name = "Test process",
            ExecutablePath = executable!,
            WorkingDirectory = Path.GetDirectoryName(executable!) ?? string.Empty
        };

        var result = service.Validate(definition);

        Assert.True(result.Success, string.Join(Environment.NewLine, result.Messages));
        Assert.Empty(result.Messages);
    }

    [Fact]
    public async Task LoadMigratesSchemaOneAndPersistsUpgrade()
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);
        var legacy = CreateConfiguration("Legacy");
        legacy.SchemaVersion = 1;

        var configPath = Path.Combine(temp.Path, "config.json");
        await File.WriteAllTextAsync(
            configPath,
            JsonSerializer.Serialize(legacy, JsonDefaults.Options),
            TestContext.Current.CancellationToken);

        var loaded = await service.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ConfigurationSchema.CurrentVersion, loaded.SchemaVersion);
        Assert.Equal("Legacy", Assert.Single(loaded.Applications).Name);

        var persisted = JsonSerializer.Deserialize<AppWatcherConfiguration>(
            await File.ReadAllTextAsync(
                configPath,
                TestContext.Current.CancellationToken),
            JsonDefaults.Options);
        Assert.NotNull(persisted);
        Assert.Equal(ConfigurationSchema.CurrentVersion, persisted.SchemaVersion);

        var backupPath = Path.Combine(temp.Path, "config.backup-1.json");
        Assert.True(File.Exists(backupPath));
        var backup = JsonSerializer.Deserialize<AppWatcherConfiguration>(
            await File.ReadAllTextAsync(
                backupPath,
                TestContext.Current.CancellationToken),
            JsonDefaults.Options);
        Assert.NotNull(backup);
        Assert.Equal(1, backup.SchemaVersion);

        var log = await File.ReadAllTextAsync(
            Path.Combine(temp.Path, "appwatcher-fallback.log"),
            TestContext.Current.CancellationToken);
        Assert.Contains("ConfigurationMigration", log);
        Assert.Contains("schema v1", log);
    }

    [Fact]
    public async Task LoadMigratesSchemaTwoHangDetectionToRestartAction()
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);

        // Schema 2 には hangAction がなく、応答なし検出は常に強制終了だった。
        var schemaTwoJson = """
            {
              "schemaVersion": 2,
              "applications": [
                { "name": "Detects", "executablePath": "C:\\Apps\\A.exe", "detectHangs": true },
                { "name": "Ignores", "executablePath": "C:\\Apps\\B.exe", "detectHangs": false }
              ]
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "config.json"), schemaTwoJson, TestContext.Current.CancellationToken);

        var loaded = await service.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ConfigurationSchema.CurrentVersion, loaded.SchemaVersion);
        Assert.Equal(HangAction.Restart, loaded.Applications.Single(a => a.Name == "Detects").HangAction);
        Assert.Equal(HangAction.LogOnly, loaded.Applications.Single(a => a.Name == "Ignores").HangAction);
    }

    [Theory]
    [InlineData(1, "null")]
    [InlineData(2, "null")]
    [InlineData(3, "null")]
    [InlineData(2, "[null]")]
    [InlineData(3, "[null]")]
    public async Task LoadToleratesNullApplicationsDuringMigration(int schemaVersion, string applicationsJson)
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);

        // 手で編集された設定の null を、移行処理の例外で起動不能にしない。
        var json = $$"""
            { "schemaVersion": {{schemaVersion}}, "global": null, "applications": {{applicationsJson}} }
            """;
        await File.WriteAllTextAsync(Path.Combine(temp.Path, "config.json"), json, TestContext.Current.CancellationToken);

        var loaded = await service.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ConfigurationSchema.CurrentVersion, loaded.SchemaVersion);
        Assert.NotNull(loaded.Global);
        Assert.Empty(loaded.Applications);
    }

    [Fact]
    public async Task LoadKeepsExplicitHangActionInCurrentSchema()
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);
        var configuration = CreateConfiguration("Current");
        configuration.Applications[0].DetectHangs = true;
        configuration.Applications[0].HangAction = HangAction.LogOnly;
        await service.SaveAsync(configuration, TestContext.Current.CancellationToken);

        var loaded = await service.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HangAction.LogOnly, Assert.Single(loaded.Applications).HangAction);
    }

    [Fact]
    public async Task LoadTreatsMissingSchemaVersionAsLegacySchemaOne()
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);
        var configPath = Path.Combine(temp.Path, "config.json");

        var legacyJson = """
            {
              "applications": [
                {
                  "name": "PreVersioned",
                  "executablePath": "C:\\Apps\\Legacy.exe"
                }
              ],
              "global": {
                "eventRetentionDays": 30
              }
            }
            """;

        await File.WriteAllTextAsync(
            configPath,
            legacyJson,
            TestContext.Current.CancellationToken);

        var loaded = await service.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ConfigurationSchema.CurrentVersion, loaded.SchemaVersion);
        var app = Assert.Single(loaded.Applications);
        Assert.Equal("PreVersioned", app.Name);
        Assert.NotEqual(Guid.Empty, app.Id);
    }

    [Fact]
    public async Task FutureSchemaDoesNotFallBackToOlderBackup()
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);

        await service.SaveAsync(
            CreateConfiguration("OlderBackup"),
            TestContext.Current.CancellationToken);

        var future = CreateConfiguration("Future");
        future.SchemaVersion = ConfigurationSchema.CurrentVersion + 10;

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "config.json"),
            JsonSerializer.Serialize(future, JsonDefaults.Options),
            TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<UnsupportedConfigurationSchemaException>(
            () => service.LoadAsync(TestContext.Current.CancellationToken));

        Assert.Equal(ConfigurationSchema.CurrentVersion + 10, exception.SchemaVersion);
        Assert.Equal(ConfigurationSchema.CurrentVersion, exception.SupportedVersion);
    }

    [Fact]
    public async Task SaveAlwaysStampsCurrentSchemaVersion()
    {
        using var temp = new TempDirectory();
        var service = new ConfigService(temp.Path);
        var configuration = CreateConfiguration("Stamp");
        configuration.SchemaVersion = 1;

        await service.SaveAsync(
            configuration,
            TestContext.Current.CancellationToken);

        Assert.Equal(ConfigurationSchema.CurrentVersion, configuration.SchemaVersion);

        var saved = JsonSerializer.Deserialize<AppWatcherConfiguration>(
            await File.ReadAllTextAsync(
                Path.Combine(temp.Path, "config.json"),
                TestContext.Current.CancellationToken),
            JsonDefaults.Options);

        Assert.NotNull(saved);
        Assert.Equal(ConfigurationSchema.CurrentVersion, saved.SchemaVersion);
    }

    private static AppWatcherConfiguration CreateConfiguration(
        string name,
        Guid? id = null) =>
        new()
        {
            Applications =
            [
                new ApplicationDefinition
                {
                    Id = id ?? Guid.NewGuid(),
                    Name = name,
                    ExecutablePath = @"C:\Apps\Example.exe",
                    WorkingDirectory = @"C:\Apps",
                    Privilege = PrivilegeLevel.Administrator,
                    AttachExisting = true
                }
            ]
        };

    private static async Task<string> ReadBackupNameAsync(
        string directory,
        int generation)
    {
        var path = Path.Combine(
            directory,
            $"config.backup-{generation}.json");

        Assert.True(File.Exists(path), $"Expected backup file: {path}");

        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        var configuration = JsonSerializer.Deserialize<AppWatcherConfiguration>(
            json,
            JsonDefaults.Options);

        Assert.NotNull(configuration);
        return Assert.Single(configuration.Applications).Name;
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "AppWatcher.Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // Test cleanup must not hide the actual assertion result.
            }
        }
    }
}
