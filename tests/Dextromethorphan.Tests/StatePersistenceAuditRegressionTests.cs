using System.IO.Compression;
using System.Text.Json;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Settings;
using Dextromethorphan.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace Dextromethorphan.Tests;

public sealed class StatePersistenceAuditRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Dextromethorphan.Tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedDatabaseRestoreDoesNotPublishImportedSettingsOrLeaveImportedLibrary(bool hasExistingDatabase)
    {
        var token = TestContext.Current.CancellationToken;
        var paths = new AppPaths(_root);
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(token);
        await settings.UpdateAsync(s => s.Theme = "Light", token);
        var library = new SqliteLibraryRepository(paths);
        if (hasExistingDatabase)
        {
            await library.InitializeAsync(token);
            await library.UpsertAsync(new Track { Path = Path.Combine(_root, "original.flac"), Title = "Original" }, token);
        }

        // SQLite can pass quick_check but still lack the application schema.
        var unusable = Path.Combine(_root, "not-a-library.db");
        await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = unusable, Pooling = false }.ToString()))
        {
            await db.OpenAsync(token);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = $"CREATE TABLE fixture(value TEXT); PRAGMA user_version={SqliteLibraryRepository.CurrentSchemaVersion};";
            await cmd.ExecuteNonQueryAsync(token);
        }
        var bundle = Path.Combine(_root, "fixture.dexbackup");
        using (var archive = ZipFile.Open(bundle, ZipArchiveMode.Create))
        {
            static void PutJson<T>(ZipArchive archive, string name, T value)
            {
                using var stream = archive.CreateEntry(name).Open();
                JsonSerializer.Serialize(stream, value);
            }
            PutJson(archive, "manifest.json", new UserDataBackupManifest
            {
                AppSettingsSchema = AppSettings.CurrentSchemaVersion,
                DatabaseSchema = SqliteLibraryRepository.CurrentSchemaVersion
            });
            PutJson(archive, "settings.json", new AppSettings { Theme = "Amoled" });
            archive.CreateEntryFromFile(unusable, "library.db");
        }

        var changes = 0;
        settings.Changed += (_, _) => changes++;
        var service = new UserDataBackupService(paths, settings, library);
        await Assert.ThrowsAsync<DatabaseMigrationException>(() => service.RestoreAsync(bundle, token));
        Assert.Equal(0, changes);
        Assert.Equal("Light", settings.Current.Theme);
        var reopened = new JsonSettingsService(paths);
        await reopened.InitializeAsync(token);
        Assert.Equal("Light", reopened.Current.Theme);
        if (hasExistingDatabase)
            Assert.Equal("Original", Assert.Single(await library.GetAllAsync(token)).Title);
        else
            Assert.False(File.Exists(paths.DatabaseFile));
    }

    [Fact]
    public async Task FailedSettingsImportCannotChangeLiveSettings()
    {
        var token = TestContext.Current.CancellationToken;
        var paths = new AppPaths(_root);
        var settings = new JsonSettingsService(paths);
        await settings.InitializeAsync(token);
        await settings.UpdateAsync(s => s.Theme = "Light", token);
        var incoming = Path.Combine(_root, "incoming.json");
        await File.WriteAllTextAsync(incoming, JsonSerializer.Serialize(new AppSettings { Theme = "Amoled" }), token);
        // A deterministic write fault before the atomic replace. No process or real profile is involved.
        Directory.CreateDirectory(paths.SettingsFile + ".tmp");
        var changes = 0;
        settings.Changed += (_, _) => changes++;
        var err = await Record.ExceptionAsync(() => settings.ImportAsync(incoming, token));
        Assert.True(err is IOException or UnauthorizedAccessException, $"Expected a settings-write failure, got {err}");
        Assert.Equal("Light", settings.Current.Theme);
        Assert.Equal(0, changes);
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(paths.SettingsFile, token));
        Assert.Equal("Light", saved.RootElement.GetProperty("Theme").GetString());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
