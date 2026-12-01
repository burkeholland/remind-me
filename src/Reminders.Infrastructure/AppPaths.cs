using System.Security.Cryptography;
using System.Text;

namespace Reminders.Infrastructure;

public static class AppPaths
{
    public static string Root =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "iCloudRemindersWindows");

    public static string AccountDirectory(string username)
    {
        var normalized = username.Trim().ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return Path.Combine(Root, "accounts", hash.ToLowerInvariant());
    }

    public static string DatabasePath(string username) =>
        Path.Combine(AccountDirectory(username), "cache.db");

    public static string SettingsPath =>
        Path.Combine(Root, "settings.json");

    public static (string Python, string WorkerRoot) LocateWorker(string? baseDirectory = null)
    {
        var root = Path.GetFullPath(baseDirectory ?? AppContext.BaseDirectory);
        var bundledRuntime = Path.Combine(root, "python");
        if (Directory.Exists(bundledRuntime))
        {
            var bundledPython = Path.Combine(bundledRuntime, "python.exe");
            if (File.Exists(bundledPython) && File.Exists(Path.Combine(root, "worker", "runtime.py")))
            {
                return (bundledPython, root);
            }
            throw new InvalidOperationException(
                "The bundled iCloud worker is incomplete. Extract the entire download again.");
        }

        var directory = new DirectoryInfo(root);
        while (directory is not null)
        {
            var python = Path.Combine(directory.FullName, ".venv-x64", "Scripts", "python.exe");
            var worker = Path.Combine(directory.FullName, "worker");
            if (File.Exists(python) && Directory.Exists(worker))
            {
                return (python, directory.FullName);
            }
            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "The iCloud worker runtime was not found. Extract the entire download, or run the documented developer setup.");
    }
}
