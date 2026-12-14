using Serilog;
using System.IO;

namespace LightOCR.App.Services;

public class SettingsService
{
    public string SettingsPath { get; }
    public string DataDirectory { get; }

    public SettingsService(bool? portableMode = null) : this(
        (portableMode ?? File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.flag")))
            ? Path.Combine(AppContext.BaseDirectory, "data")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LightOCR"))
    { }

    internal SettingsService(string directory)
    {
        DataDirectory = directory;
        Directory.CreateDirectory(directory);
        SettingsPath = Path.Combine(directory, "settings.json");
    }

    private sealed record HistoryEntry(DateTimeOffset Time, string Text);

    public async Task SaveHistoryAsync(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var path = Path.Combine(DataDirectory, "history.json");
        var entries = File.Exists(path)
            ? System.Text.Json.JsonSerializer.Deserialize<List<HistoryEntry>>(await File.ReadAllTextAsync(path).ConfigureAwait(false))
            : null;
        entries ??= new();
        entries.Insert(0, new HistoryEntry(DateTimeOffset.Now, text));
        var json = System.Text.Json.JsonSerializer.Serialize(entries.Take(50),
            new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
        await File.WriteAllTextAsync(path + ".tmp", json).ConfigureAwait(false);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public T Load<T>() where T : new()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var result = System.Text.Json.JsonSerializer.Deserialize<T>(json);
                if (result != null)
                    return result;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load settings, restoring defaults");
            BackupBrokenSettings();
        }

        return new T();
    }

    public void Save<T>(T settings)
    {
        var dir = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(dir);

        var tempPath = SettingsPath + ".tmp";
        var json = System.Text.Json.JsonSerializer.Serialize(settings, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true
        });

        File.WriteAllText(tempPath, json);
        File.Move(tempPath, SettingsPath, overwrite: true);
    }

    private void BackupBrokenSettings()
    {
        if (File.Exists(SettingsPath))
        {
            var backup = SettingsPath + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json";
            File.Move(SettingsPath, backup);
            Log.Information("Backed up broken settings to {Backup}", backup);
        }
    }
}
