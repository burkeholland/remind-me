using System.Text.Json;
using Reminders.Infrastructure;

namespace Reminders_App;

public sealed class AppSettings
{
    public string? Username { get; set; }
    public bool RememberPassword { get; set; }
    public bool ShowCompleted { get; set; } = true;
    public bool AlwaysOnTop { get; set; }

    public static async Task<AppSettings> LoadAsync()
    {
        try
        {
            await using var stream = File.OpenRead(AppPaths.SettingsPath);
            return await JsonSerializer.DeserializeAsync<AppSettings>(stream) ?? new();
        }
        catch (FileNotFoundException)
        {
            return new();
        }
    }

    public async Task SaveAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.SettingsPath)!);
        var temporary = AppPaths.SettingsPath + ".tmp";
        await using (var stream = File.Create(temporary))
        {
            await JsonSerializer.SerializeAsync(stream, this, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            await stream.FlushAsync();
        }
        File.Move(temporary, AppPaths.SettingsPath, true);
    }
}
