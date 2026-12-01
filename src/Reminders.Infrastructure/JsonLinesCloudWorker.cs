using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reminders.Core;

namespace Reminders.Infrastructure;

public sealed class JsonLinesCloudWorker : ICloudWorker
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly Process _process;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Task _stdoutLoop;
    private readonly Task _stderrLoop;
    private readonly string _stderrPath;
    private bool _disposed;

    private static readonly System.Text.UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public JsonLinesCloudWorker()
    {
        var (python, workerRoot) = AppPaths.LocateWorker();
        Directory.CreateDirectory(Path.Combine(AppPaths.Root, "logs"));
        _stderrPath = Path.Combine(AppPaths.Root, "logs", $"worker-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log");
        _process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = python,
                WorkingDirectory = workerRoot,
                ArgumentList =
                {
                    "-E",
                    "-s",
                    "-B",
                    "-m",
                    "worker.runtime"
                },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Utf8NoBom,
                StandardOutputEncoding = Utf8NoBom,
                StandardErrorEncoding = Utf8NoBom
            }
        };
        _process.Start();
        _stdoutLoop = ReadStdoutAsync();
        _stderrLoop = ReadStderrAsync();
    }

    public async Task<ConnectionResult> ConnectAsync(
        string username,
        string? password,
        bool useStoredPassword,
        bool rememberPassword,
        CancellationToken cancellationToken = default)
    {
        return await RequestAsync<ConnectionResult>("authenticate", new
        {
            username,
            password,
            use_stored_password = useStoredPassword,
            remember_password = rememberPassword
        }, cancellationToken);
    }

    public Task<ConnectionResult> VerifyTwoFactorAsync(
        string code,
        CancellationToken cancellationToken = default) =>
        RequestAsync<ConnectionResult>("verify_2fa", new { code }, cancellationToken);

    public Task ForgetAsync(CancellationToken cancellationToken = default) =>
        RequestAsync<object?>("forget", new { }, cancellationToken);

    public Task<ReminderSync> SyncAsync(
        string? cursor,
        CancellationToken cancellationToken = default) =>
        RequestAsync<ReminderSync>("sync", new { cursor }, cancellationToken);

    public Task<ReminderItem> CreateAsync(
        ReminderItem reminder,
        string clientMutationId,
        CancellationToken cancellationToken = default) =>
        RequestAsync<ReminderItem>("create", new
        {
            reminder,
            client_mutation_id = clientMutationId
        }, cancellationToken);

    public Task<ReminderItem> UpdateAsync(
        ReminderItem reminder,
        string expectedRemoteTag,
        CancellationToken cancellationToken = default) =>
        RequestAsync<ReminderItem>("update", new
        {
            reminder,
            expected_remote_tag = expectedRemoteTag
        }, cancellationToken);

    public Task DeleteAsync(
        ReminderItem reminder,
        string expectedRemoteTag,
        CancellationToken cancellationToken = default) =>
        RequestAsync<object?>("delete", new
        {
            reminder,
            expected_remote_tag = expectedRemoteTag
        }, cancellationToken);

    private async Task<T> RequestAsync<T>(
        string action,
        object parameters,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_process.HasExited)
        {
            throw new InvalidOperationException("The iCloud worker stopped unexpectedly.");
        }

        var id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, completion))
        {
            throw new InvalidOperationException("A duplicate worker request ID was generated.");
        }

        try
        {
            var request = JsonSerializer.Serialize(new
            {
                id,
                action,
                @params = parameters
            }, SerializerOptions);
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                await _process.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken);
                await _process.StandardInput.FlushAsync(cancellationToken);
            }
            finally
            {
                _writeLock.Release();
            }

            var response = await completion.Task.WaitAsync(cancellationToken);
            if (!response.TryGetProperty("ok", out var okElement) || !okElement.GetBoolean())
            {
                var category = response.TryGetProperty("error", out var error) &&
                    error.TryGetProperty("category", out var categoryElement)
                        ? categoryElement.GetString()
                        : null;
                var message = response.TryGetProperty("error", out error) &&
                    error.TryGetProperty("message", out var messageElement)
                        ? messageElement.GetString()
                        : "The iCloud worker rejected the request.";
                throw category switch
                {
                    "conflict" => new ConflictException(message ?? "The remote reminder changed."),
                    "reauthentication" => new ReauthenticationRequiredException(
                        message ?? "Sign in to iCloud again."),
                    _ => new InvalidOperationException(
                        message ?? "The iCloud worker request failed.")
                };
            }

            if (!response.TryGetProperty("data", out var data))
            {
                if (typeof(T) == typeof(object))
                {
                    return (T)(object)null!;
                }
                throw new InvalidOperationException("The iCloud worker returned no data.");
            }
            if (data.ValueKind == JsonValueKind.Null)
            {
                return default!;
            }

            return data.Deserialize<T>(SerializerOptions)
                ?? throw new InvalidOperationException("The iCloud worker returned invalid data.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReadStdoutAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var id = document.RootElement.GetProperty("id").GetString();
                    if (id is not null && _pending.TryGetValue(id, out var completion))
                    {
                        completion.TrySetResult(document.RootElement.Clone());
                    }
                }
                catch (JsonException)
                {
                    await File.AppendAllTextAsync(
                        _stderrPath,
                        $"{DateTimeOffset.UtcNow:O} invalid worker response{Environment.NewLine}");
                }
            }
        }
        finally
        {
            foreach (var completion in _pending.Values)
            {
                completion.TrySetException(
                    new InvalidOperationException("The iCloud worker closed its response stream."));
            }
        }
    }

    private async Task ReadStderrAsync()
    {
        try
        {
            var text = await _process.StandardError.ReadToEndAsync();
            if (text.Length > 0)
            {
                await File.AppendAllTextAsync(_stderrPath, text);
            }
        }
        catch (IOException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        try
        {
            // A worker stuck on a slow Apple call never answers, so don't wait for it forever.
            using var reply = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await RequestAsync<object?>("shutdown", new { }, reply.Token);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _process.WaitForExitAsync(wait.Token);
        }
        catch (Exception)
        {
        }
        _disposed = true;
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
        await _stdoutLoop;
        await _stderrLoop;
        _process.Dispose();
        _writeLock.Dispose();
    }
}
