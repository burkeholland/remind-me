using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Reminders.Core;

public sealed record ReminderList(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("color")] string? Color = null,
    [property: JsonPropertyName("count")] int Count = 0)
{
    [JsonIgnore]
    public string FormattedCount => Count.ToString("N0");
}

public sealed class ReminderItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private bool _isCompleting;

    public event PropertyChangedEventHandler? PropertyChanged;

    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("list_id")]
    public required string ListId { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; set; }

    [JsonPropertyName("notes")]
    public string Notes { get; set; } = "";

    [JsonPropertyName("completed")]
    public bool Completed { get; set; }

    [JsonPropertyName("due_utc")]
    public DateTimeOffset? DueUtc { get; set; }

    [JsonPropertyName("all_day")]
    public bool AllDay { get; set; }

    [JsonPropertyName("time_zone")]
    public string? TimeZone { get; set; }

    [JsonPropertyName("priority")]
    public int Priority { get; set; }

    [JsonPropertyName("flagged")]
    public bool Flagged { get; set; }

    [JsonPropertyName("remote_tag")]
    public string? RemoteTag { get; set; }

    [JsonPropertyName("deleted")]
    public bool Deleted { get; set; }

    [JsonPropertyName("modified_utc")]
    public DateTimeOffset? ModifiedUtc { get; set; }

    [JsonPropertyName("unsupported")]
    public bool Unsupported { get; set; }

    [JsonIgnore]
    public bool IsPending { get; set; }

    [JsonIgnore]
    public bool HasConflict { get; set; }

    [JsonIgnore]
    public string ListTitle { get; set; } = "Reminders";

    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsCollapsedRow));
            }
        }
    }

    [JsonIgnore]
    public bool IsCollapsedRow => !_isSelected;

    [JsonIgnore]
    public bool IsCompleting
    {
        get => _isCompleting;
        set
        {
            if (_isCompleting != value)
            {
                _isCompleting = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanInteract));
                OnPropertyChanged(nameof(CanInlineEdit));
            }
        }
    }

    [JsonIgnore]
    public bool CanInteract => !IsCompleting;

    [JsonIgnore]
    public bool CanInlineEdit => !Unsupported && !Deleted && !IsCompleting;

    [JsonIgnore]
    public bool IsOverdue =>
        !Completed &&
        DueUtc is { } due &&
        due.ToLocalTime().Date < DateTimeOffset.Now.Date;

    [JsonIgnore]
    public string RowDueText
    {
        get
        {
            if (DueUtc is not { } due)
            {
                return "";
            }
            var local = due.ToLocalTime();
            var today = DateTimeOffset.Now.Date;
            if (local.Date == today)
            {
                return AllDay ? "Today" : local.ToString("h:mm tt");
            }
            if (local.Date == today.AddDays(-1))
            {
                return "Yesterday";
            }
            if (local.Date == today.AddDays(1))
            {
                return "Tomorrow";
            }
            if (local.Date.Year == today.Year)
            {
                return local.ToString("MMM d");
            }
            return local.ToString("MMM d, yyyy");
        }
    }

    [JsonIgnore]
    public string NotesPreviewText
    {
        get
        {
            var noteLine = (Notes ?? "")
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (string.IsNullOrWhiteSpace(noteLine))
            {
                return "";
            }
            return noteLine.Length > 72 ? noteLine[..69] + "..." : noteLine;
        }
    }

    [JsonIgnore]
    public bool HasNotesPreview => !string.IsNullOrWhiteSpace(NotesPreviewText);

    [JsonIgnore]
    public string DatePillLabel
    {
        get
        {
            if (DueUtc is not { } due)
            {
                return "◷ Set Date";
            }
            var local = due.ToLocalTime().Date;
            var today = DateTimeOffset.Now.Date;
            if (local == today)
            {
                return "◷ Today";
            }
            if (local == today.AddDays(1))
            {
                return "◷ Tomorrow";
            }
            if (local == today.AddDays(-1))
            {
                return "◷ Yesterday";
            }
            return "◷ " + due.ToLocalTime().ToString("MMM d");
        }
    }

    [JsonIgnore]
    public string TimePillLabel
    {
        get
        {
            if (DueUtc is not { } due)
            {
                return "◔ Set Time";
            }
            if (AllDay)
            {
                return "◔ All Day";
            }
            return "◔ " + due.ToLocalTime().ToString("h:mm tt");
        }
    }

    [JsonIgnore]
    public string FlagPillLabel => Flagged ? "⚑ Flagged" : "⚑ Flag";

    [JsonIgnore]
    public string CompletedStatusText
    {
        get
        {
            if (ModifiedUtc is not { } mod)
            {
                return "Completed";
            }
            var elapsed = DateTimeOffset.UtcNow - mod;
            if (elapsed.TotalMinutes < 1.5)
            {
                return "Completed just now";
            }
            if (elapsed.TotalMinutes < 60)
            {
                var mins = Math.Max(1, (int)Math.Round(elapsed.TotalMinutes));
                return $"Completed {mins}m ago";
            }
            var local = mod.ToLocalTime();
            var today = DateTimeOffset.Now.Date;
            if (local.Date == today)
            {
                return $"Completed {local:h:mm tt}";
            }
            if (local.Date == today.AddDays(-1))
            {
                return "Completed yesterday";
            }
            return $"Completed {local:MMM d}";
        }
    }

    public void NotifyChanged()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Notes));
        OnPropertyChanged(nameof(Completed));
        OnPropertyChanged(nameof(DueUtc));
        OnPropertyChanged(nameof(AllDay));
        OnPropertyChanged(nameof(Flagged));
        OnPropertyChanged(nameof(Priority));
        OnPropertyChanged(nameof(IsOverdue));
        OnPropertyChanged(nameof(RowDueText));
        OnPropertyChanged(nameof(NotesPreviewText));
        OnPropertyChanged(nameof(HasNotesPreview));
        OnPropertyChanged(nameof(DatePillLabel));
        OnPropertyChanged(nameof(TimePillLabel));
        OnPropertyChanged(nameof(FlagPillLabel));
        OnPropertyChanged(nameof(CompletedStatusText));
        OnPropertyChanged(nameof(SubtitleText));
        OnPropertyChanged(nameof(PillText));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    [JsonIgnore]
    public string SubtitleText
    {
        get
        {
            var noteLine = (Notes ?? "")
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(line => !line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                                         !line.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
            var context = !string.IsNullOrWhiteSpace(noteLine)
                ? (noteLine.Length > 48 ? noteLine[..45] + "..." : noteLine)
                : DueUtc is { } due
                    ? FormatDateContext(due.ToLocalTime(), AllDay)
                    : "Anytime";
            var extras = new List<string>();
            if (Flagged)
            {
                extras.Add("Flagged");
            }
            if (Priority == 1)
            {
                extras.Add("High priority");
            }
            else if (Priority == 5)
            {
                extras.Add("Medium priority");
            }
            else if (Priority == 9)
            {
                extras.Add("Low priority");
            }
            if (Unsupported)
            {
                extras.Add("Recurring");
            }
            if (HasConflict)
            {
                extras.Add("Needs review");
            }
            else if (IsPending)
            {
                extras.Add("Queued");
            }
            var suffix = extras.Count > 0 ? " · " + string.Join(" · ", extras) : "";
            return $"{ListTitle} · {context}{suffix}";
        }
    }

    [JsonIgnore]
    public string PillText
    {
        get
        {
            if (DueUtc is not { } due)
            {
                return "Anytime";
            }
            if (AllDay)
            {
                return "All day";
            }
            return due.ToLocalTime().ToString("h:mm tt");
        }
    }

    private static string FormatDateContext(DateTimeOffset localDue, bool allDay)
    {
        var today = DateTimeOffset.Now.Date;
        if (localDue.Date == today)
        {
            return allDay ? "All day today" : "Scheduled today";
        }
        if (localDue.Date == today.AddDays(1))
        {
            return "Tomorrow";
        }
        if (localDue.Date.Year == today.Year)
        {
            return localDue.ToString("MMM d");
        }
        return localDue.ToString("MMM d, yyyy");
    }

    public ReminderItem Copy() => (ReminderItem)MemberwiseClone();
}

public enum MutationKind
{
    Create,
    Update,
    Delete
}

public enum MutationState
{
    Pending,
    Sending,
    Failed,
    Conflict
}

public sealed record PendingMutation(
    string Id,
    MutationKind Kind,
    string ReminderId,
    ReminderItem Payload,
    string? ExpectedRemoteTag,
    MutationState State,
    string? Error,
    DateTimeOffset CreatedUtc);

public sealed record ReminderSnapshot(
    IReadOnlyList<ReminderList> Lists,
    IReadOnlyList<ReminderItem> Reminders);

public sealed record ReminderSync(
    [property: JsonPropertyName("full")] bool Full,
    [property: JsonPropertyName("cursor")] string Cursor,
    [property: JsonPropertyName("lists")] IReadOnlyList<ReminderList> Lists,
    [property: JsonPropertyName("reminders")] IReadOnlyList<ReminderItem> Reminders,
    [property: JsonPropertyName("deleted_ids")] IReadOnlyList<string> DeletedIds,
    [property: JsonPropertyName("more")] bool More = false);

public sealed record ConnectionResult(
    bool Trusted,
    bool RequiresTwoFactor,
    bool UsedStoredPassword,
    string? Message = null);

public sealed record SyncResult(
    int Downloaded,
    int Sent,
    int Conflicts,
    DateTimeOffset CompletedUtc);

public static class ReminderRules
{
    public static bool SupportsEditing(ReminderItem reminder) =>
        !reminder.Unsupported && !reminder.Deleted;

    public static bool IsNotificationEligible(ReminderItem reminder, DateTimeOffset now) =>
        !reminder.Completed &&
        !reminder.Deleted &&
        !reminder.AllDay &&
        reminder.DueUtc is { } due &&
        due <= now;
}
