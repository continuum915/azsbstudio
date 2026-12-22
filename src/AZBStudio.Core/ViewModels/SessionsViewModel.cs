using System.Globalization;
using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>An entry in the session picker; no ID means every session.</summary>
public sealed record SessionOption(string? Id)
{
    public static readonly SessionOption All = new((string?)null);

    public string Label => Id ?? "All sessions";

    public override string ToString() => Label;
}

/// <summary>
/// The session bar over the message list of a session-enabled queue or subscription: pick a session, hold its lock,
/// and read or change its stored state. Listing and peeking never lock anything; receiving and state do, because
/// Service Bus gives them only to whoever holds the session.
/// </summary>
public sealed partial class SessionsViewModel : ViewModelBase
{
    /// <summary>The picker lists at most this many sessions; others can be entered by ID.</summary>
    public const int MaxListed = 1000;

    private static readonly TimeSpan NextSessionWait = TimeSpan.FromSeconds(5);

    private readonly EntityPath _path;
    private readonly ISessionService? _service;
    private readonly ConnectionProfile? _profile;
    private readonly IDialogService? _dialogs;
    private readonly TimeProvider _time;
    private readonly Func<Func<CancellationToken, Task>, Task> _run;
    private readonly Action<string> _report;
    private bool _updating;
    private byte[]? _loadedState;
    private string? _stateOf;

    /// <param name="run">Runs an operation with the message list's busy flag and error line.</param>
    /// <param name="report">Sets the message list's status line.</param>
    public SessionsViewModel(
        EntityPath path,
        ISessionService? service,
        ConnectionProfile? profile,
        IDialogService? dialogs,
        TimeProvider time,
        Func<Func<CancellationToken, Task>, Task> run,
        Action<string> report)
    {
        _path = path;
        _service = service;
        _profile = profile;
        _dialogs = dialogs;
        _time = time;
        _run = run;
        _report = report;
    }

    /// <summary>The picked session changed, so the list should be read again.</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>The held lock was released or ran out, so its messages are no longer ours to settle.</summary>
    public event EventHandler? LockEnded;

    [ObservableProperty]
    public partial IReadOnlyList<SessionOption> Options { get; private set; } = [SessionOption.All];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateTarget), nameof(StateHint), nameof(HasStateTarget))]
    [NotifyCanExecuteChangedFor(nameof(ReadStateCommand))]
    public partial SessionOption? Selected { get; set; } = SessionOption.All;

    public string? SelectedId => Selected?.Id;

    /// <summary>"12 sessions", or why the list may not be complete.</summary>
    [ObservableProperty]
    public partial string ListText { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHolding), nameof(HeldText), nameof(StateTarget), nameof(StateHint), nameof(HasStateTarget))]
    [NotifyCanExecuteChangedFor(nameof(ReadStateCommand))]
    public partial ISessionLock? Held { get; private set; }

    public bool IsHolding => Held is not null;

    public string HeldText => Held is { } held
        ? $"You hold session {held.SessionId} until {TimeZoneInfo.ConvertTime(held.LockedUntil, _time.LocalTimeZone).ToString("HH:mm:ss", CultureInfo.CurrentCulture)}. No other consumer gets its messages while you do."
        : string.Empty;

    private bool CanModify => _service is not null && _profile?.IsReadOnly != true;

    partial void OnSelectedChanged(SessionOption? value)
    {
        if (_updating)
        {
            return;
        }

        ForgetState();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Lists the sessions again, keeping the picked one. When the broker can't list them, the IDs seen in peeked
    /// messages are offered instead.
    /// </summary>
    public async Task RefreshListAsync(IEnumerable<string?> seen, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> ids = [];
        string? problem = null;
        try
        {
            ids = _service is null ? [] : await _service.ListAsync(_path, MaxListed + 1, cancellationToken).ConfigureAwait(true);
        }
#pragma warning disable CA1031 // The messages are still worth showing without the list.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            problem = ErrorMessages.Describe(ex, _profile);
        }
#pragma warning restore CA1031

        var truncated = ids.Count > MaxListed;
        var all = ids.Take(MaxListed)
            .Concat(seen.Where(s => !string.IsNullOrEmpty(s)).Select(s => s!))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        ListText = problem is not null
            ? $"Couldn't list sessions, so only ones seen in messages are shown: {problem}"
            : truncated
                ? $"First {MaxListed:N0} sessions. Use Enter ID for others."
                : $"{all.Count:N0} {(all.Count == 1 ? "session" : "sessions")}";
        SetOptions(all, Selected ?? SessionOption.All);
    }

    private void SetOptions(IEnumerable<string> ids, SessionOption keep)
    {
        var options = new List<SessionOption> { SessionOption.All };
        options.AddRange(ids.Select(id => new SessionOption(id)));
        if (!options.Contains(keep))
        {
            options.Insert(1, keep);
        }

        // The picker clears its selection when its items change.
        _updating = true;
        try
        {
            Options = options;
            Selected = keep;
        }
        finally
        {
            _updating = false;
        }
    }

    /// <summary>Picks a session by typing its ID, for one that isn't listed.</summary>
    [RelayCommand]
    private async Task EnterIdAsync()
    {
        if (_dialogs is null
            || await _dialogs.PromptAsync("Open a session", "Session ID, exactly as the sender set it (upper and lower case matter).", "Open", SelectedId ?? string.Empty).ConfigureAwait(true) is not { Length: > 0 } id
            || id == SelectedId)
        {
            return;
        }

        var option = new SessionOption(id);
        SetOptions(Options.Where(o => o.Id is not null).Select(o => o.Id!).Append(id).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase), Selected ?? SessionOption.All);
        Selected = option;
    }

    // ---- Lock ----

    /// <summary>
    /// Locks the picked session and receives from it. With none picked, carries on with the session already held, then
    /// takes the next one with messages. A lock already held is released first, so messages not settled come round
    /// again in order. Null means no session was available.
    /// </summary>
    public async Task<IReadOnlyList<ServiceBusMessageView>?> ReceiveAsync(int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken)
    {
        var carryOn = SelectedId is null ? Held?.SessionId : null;
        await ReleaseHeldAsync().ConfigureAwait(true);
        if (carryOn is not null)
        {
            try
            {
                if (await ReceiveFromAsync(carryOn, maxMessages, maxWait, cancellationToken).ConfigureAwait(true) is { Count: > 0 } more)
                {
                    return more;
                }
            }
            catch (SessionException)
            {
                // Another consumer took it as soon as it was let go: move on to the next.
            }
        }

        return await ReceiveFromAsync(SelectedId, maxMessages, maxWait, cancellationToken).ConfigureAwait(true);
    }

    private async Task<IReadOnlyList<ServiceBusMessageView>?> ReceiveFromAsync(string? sessionId, int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken)
    {
        var held = await _service!.AcceptAsync(_path, sessionId, NextSessionWait, cancellationToken).ConfigureAwait(true);
        if (held is null)
        {
            return null;
        }

        IReadOnlyList<ServiceBusMessageView> messages;
        try
        {
            messages = await held.ReceiveAsync(maxMessages, maxWait, cancellationToken).ConfigureAwait(true);
        }
        catch
        {
            await held.DisposeAsync().ConfigureAwait(true);
            throw;
        }

        if (messages.Count == 0)
        {
            await held.DisposeAsync().ConfigureAwait(true);
            return messages;
        }

        if (_stateOf != held.SessionId)
        {
            ForgetState();
        }

        Held = held;
        _ = WatchExpiryAsync(held);
        return messages;
    }

    /// <summary>Lets go of the session when its lock runs out, so the list doesn't offer to settle messages it lost.</summary>
    private async Task WatchExpiryAsync(ISessionLock held)
    {
        while (Held == held && held.LockedUntil - _time.GetUtcNow() is { Ticks: > 0 } left)
        {
            await Task.Delay(left, _time).ConfigureAwait(true);
        }

        if (Held == held)
        {
            await ReleaseHeldAsync().ConfigureAwait(true);
            _report($"The lock on session {held.SessionId} ran out. Messages you didn't settle are available again.");
        }
    }

    private async Task ReleaseHeldAsync()
    {
        if (Held is not { } held)
        {
            return;
        }

        Held = null;
        LockEnded?.Invoke(this, EventArgs.Empty);
        try
        {
            await held.DisposeAsync().ConfigureAwait(true);
        }
#pragma warning disable CA1031 // The lock may already be gone; either way it's no longer held.
        catch (Exception)
        {
        }
#pragma warning restore CA1031
    }

    [RelayCommand]
    private Task ReleaseAsync() => _run(async _ =>
    {
        if (Held is { } held)
        {
            await ReleaseHeldAsync().ConfigureAwait(true);
            _report($"Released session {held.SessionId}. Messages you didn't settle are available again.");
        }
    });

    [RelayCommand]
    private Task RenewAsync() => _run(async token =>
    {
        if (Held is { } held)
        {
            await held.RenewAsync(token).ConfigureAwait(true);
            OnPropertyChanged(nameof(HeldText));
            _report($"Renewed the lock on session {held.SessionId}.");
        }
    });

    // ---- State ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateToggleText))]
    public partial bool IsStateOpen { get; set; }

    public string StateToggleText => IsStateOpen ? "Hide state" : "Session state";

    [RelayCommand]
    private void ToggleState() => IsStateOpen = !IsStateOpen;

    /// <summary>The session whose state the panel shows: the picked one, or the one held.</summary>
    public string? StateTarget => SelectedId ?? Held?.SessionId;

    public bool HasStateTarget => StateTarget is not null && CanModify;

    public string? StateHint => !CanModify
        ? "Reading session state locks the session for a moment, so it's off on a read-only profile."
        : StateTarget is null ? "Pick a session to see its state." : null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveStateCommand), nameof(ClearStateCommand))]
    public partial bool IsStateLoaded { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveStateCommand))]
    public partial bool IsStateBinary { get; private set; }

    /// <summary>The state as text, editable unless it's binary.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveStateCommand))]
    public partial string StateText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StateSummary { get; private set; } = string.Empty;

    private bool CanReadState() => HasStateTarget;

    private bool CanSaveState() => CanModify && IsStateLoaded && !IsStateBinary && StateText.Length > 0
        && !Encoding.UTF8.GetBytes(StateText).AsSpan().SequenceEqual(_loadedState);

    private bool CanClearState() => CanModify && IsStateLoaded && _loadedState is not null;

    private void ForgetState()
    {
        _stateOf = null;
        ShowState(null);
        IsStateLoaded = false;
        StateSummary = string.Empty;
    }

    private void ShowState(byte[]? state)
    {
        _loadedState = state;
        string? text = null;
        try
        {
            text = state is null ? string.Empty : new UTF8Encoding(false, true).GetString(state);
        }
        catch (DecoderFallbackException)
        {
        }

        IsStateBinary = text is null;
        StateText = text ?? string.Empty;
        StateSummary = state is null
            ? "No state set."
            : IsStateBinary ? $"{state.Length:N0} bytes of binary data, which can't be edited here." : $"{state.Length:N0} bytes";
        SaveStateCommand.NotifyCanExecuteChanged();
        ClearStateCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanReadState))]
    private Task ReadStateAsync() => _run(async token =>
    {
        if (StateTarget is not { } id)
        {
            return;
        }

        var state = await WithSessionAsync(id, s => s.GetStateAsync(token), token).ConfigureAwait(true);
        _stateOf = id;
        ShowState(state?.ToArray());
        IsStateLoaded = true;
    });

    [RelayCommand(CanExecute = nameof(CanSaveState))]
    private Task SaveStateAsync() => ChangeStateAsync(
        Encoding.UTF8.GetBytes(StateText),
        "Save session state?",
        "Replaces the state of session {0} in {1} on {2}. Its consumer will read this the next time it opens the session.",
        "Save state",
        "Saved the state of session {0}.");

    [RelayCommand(CanExecute = nameof(CanClearState))]
    private Task ClearStateAsync() => ChangeStateAsync(
        null,
        "Clear session state?",
        "Removes the state of session {0} in {1} on {2}. This can't be undone.",
        "Clear state",
        "Cleared the state of session {0}.");

    private async Task ChangeStateAsync(byte[]? state, string title, string message, string label, string done)
    {
        if (_stateOf is not { } id)
        {
            return;
        }

        var text = string.Format(CultureInfo.CurrentCulture, message, id, _path, _profile?.Name ?? "this profile");
        if (_dialogs is not null && !await _dialogs.ConfirmAsync(title, text, label).ConfigureAwait(true))
        {
            return;
        }

        var before = _loadedState;
        await _run(async token =>
        {
            await WithSessionAsync(id, async s =>
            {
                // A consumer may have moved the session on since it was read; don't write over that unseen.
                var now = (await s.GetStateAsync(token).ConfigureAwait(true))?.ToArray();
                if (!(now is null ? before is null : before is not null && now.AsSpan().SequenceEqual(before)))
                {
                    throw new SessionException($"The state of session {id} changed since you read it. Read it again first.");
                }

                // The cast matters: a plain null converts to empty memory, which would store an empty state, not clear it.
                await s.SetStateAsync(state is null ? (ReadOnlyMemory<byte>?)null : state, token).ConfigureAwait(true);
                return true;
            }, token).ConfigureAwait(true);
            ShowState(state);
            _report(string.Format(CultureInfo.CurrentCulture, done, id));
        }).ConfigureAwait(true);
    }

    /// <summary>Uses the held lock when it's this session's, else locks the session only for the call.</summary>
    private async Task<T> WithSessionAsync<T>(string id, Func<ISessionLock, Task<T>> action, CancellationToken cancellationToken)
    {
        if (Held is { } held && held.SessionId == id)
        {
            return await action(held).ConfigureAwait(true);
        }

        var brief = await _service!.AcceptAsync(_path, id, NextSessionWait, cancellationToken).ConfigureAwait(true)
            ?? throw SessionException.InUse(id);
        await using (brief.ConfigureAwait(true))
        {
            return await action(brief).ConfigureAwait(true);
        }
    }

    // ---- Purge ----

    public Task<SessionPurgeResult> PurgeAsync(IProgress<long> progress, CancellationToken cancellationToken) =>
        _service!.PurgeAsync(_path, SelectedId, progress, cancellationToken);

    /// <summary>Lets go of the held session, so a purge can take it.</summary>
    public Task ReleaseForPurgeAsync() => ReleaseHeldAsync();
}
