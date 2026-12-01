using System.Text.Json;
using Reminders.Infrastructure;

namespace Reminders_App;

public sealed class AppSettings
{
    public string? Username { get; set; }
    public bool RememberPassword { get; set; } = true;
    public bool? PasswordSaved { get; set; }
    public bool ShowCompleted { get; set; } = true;
    public bool AlwaysOnTop { get; set; }

    public static async Task<AppSettings> LoadAsync()
    {
        try
        {
            await using var stream = File.OpenRead(AppPaths.SettingsPath);
            var settings = await JsonSerializer.DeserializeAsync<AppSettings>(stream) ?? new();
            // Settings from v0.1.0 had no PasswordSaved flag; Remember meant a password was kept.
            settings.PasswordSaved ??= settings.RememberPassword &&
                !string.IsNullOrWhiteSpace(settings.Username);
            return settings;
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
