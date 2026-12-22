using AZBStudio.Core.Diagnostics;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

// What this key or account may do, and what the namespace's pricing tier has.
public sealed partial class MainWindowViewModel
{
    /// <summary>The connected namespace, or null on the emulator and when the key or account may not read it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TierText), nameof(HasTopics))]
    [NotifyCanExecuteChangedFor(nameof(NewEntityCommand))]
    public partial NamespaceInfo? Namespace { get; private set; }

    /// <summary>
    /// The namespace refused to list its entities, but messages may still be read or sent. The list then holds what was
    /// cached and what the user adds by name.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanModifyEntities), nameof(LimitedAccessText), nameof(SidebarFootText))]
    [NotifyCanExecuteChangedFor(nameof(NewEntityCommand), nameof(EditEntityCommand), nameof(DeleteEntityCommand), nameof(RecreateCommand),
        nameof(OpenDashboardCommand), nameof(ClearCacheCommand), nameof(AddEntityByNameCommand))]
    public partial bool IsLimitedAccess { get; private set; }

    public string? TierText => Namespace is { Tier: not NamespaceTier.Unknown and var tier } ? $"{tier} tier" : null;

    /// <summary>False only on the Basic tier, which has queues alone.</summary>
    public bool HasTopics => Namespace?.IsBasic != true;

    public string LimitedAccessText
    {
        get
        {
            var (who, needs) = ConnectedProfile is AzureProfile { AuthMode: AzureAuthMode.EntraId }
                ? ("account", "the Azure Service Bus Data Owner role")
                : ("key", "the Manage right");
            return $"This {who} can't list the namespace's entities, which takes {needs}. Add the queues and topics you use by name. Reading and sending work as far as the {who} allows; counts and settings aren't available.";
        }
    }

    /// <summary>
    /// Asks the namespace who it is. A refusal is remembered as "not known"; anything that means the connection can't
    /// work at all is thrown, before the listings each repeat it.
    /// </summary>
    private async Task ReadNamespaceAsync(IProfileConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            var info = await connection.Entities.GetNamespaceAsync(cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            Namespace = info;
        }
        catch (Exception ex) when (ServiceErrors.Classify(ex) is not (ServiceErrorKind.BadKey or ServiceErrorKind.SignInFailed
            or ServiceErrorKind.NetworkBlocked or ServiceErrorKind.Unreachable) && ex is not OperationCanceledException)
        {
            AppLog.Failure("The namespace's properties couldn't be read, so its tier isn't known", ex);
        }

        AppLog.Info($"Connected to {connection.Profile.Name} ({connection.Profile.Kind}, tier {Namespace?.Tier ?? NamespaceTier.Unknown})");
    }

    /// <summary>Handles a refused listing: true when the connection goes on with limited access.</summary>
    private bool TryLimitAccess(Exception exception)
    {
        if (!LimitedAccess.CanStillConnect(exception, ConnectedProfile, Namespace is not null))
        {
            return false;
        }

        AppLog.Failure("The namespace refused to list its entities, so access is limited", exception);
        IsLimitedAccess = true;
        IsFromCache = false;
        return true;
    }

    private bool CanAddByName() => _connection is not null && IsLimitedAccess;

    /// <summary>Adds an existing entity to the list by name. Nothing changes on Azure.</summary>
    [RelayCommand(CanExecute = nameof(CanAddByName))]
    private async Task AddEntityByNameAsync()
    {
        if (_connection is not { } connection || ConnectedProfile is not { } profile)
        {
            return;
        }

        // A key for one entity says which.
        var suggested = (profile as AzureProfile)?.EntityPath;
        if (suggested is not null && Routing.Exists(suggested))
        {
            suggested = null;
        }

        var dialog = new AddEntityViewModel(
            path => Browser.Find(path) is { IsRemoved: false },
            (path, token) => connection.Messages.PeekAsync(path, Messaging.SubQueue.None, null, 1, token),
            profile,
            suggested);
        await _dialogs.AddEntityAsync(dialog).ConfigureAwait(true);
        if (!dialog.Saved || !ReferenceEquals(_connection, connection))
        {
            return;
        }

        foreach (var entity in dialog.Result)
        {
            await _cache.UpsertAsync(profile.Id, entity, DateTimeOffset.UtcNow).ConfigureAwait(true);
        }

        Browser.Load(await _cache.LoadAsync(profile.Id).ConfigureAwait(true));
        Navigate(dialog.Path);
        StatusMessage = dialog.Note is null ? $"Added {dialog.Path}." : $"Added {dialog.Path}. {dialog.Note}";
        OnPropertyChanged(nameof(SidebarFootText));
    }

    private static bool CanForget(EntityRowViewModel? row) => row is { IsAddedByName: true };

    /// <summary>Takes an entity added by name (and a topic's subscriptions) off the list. Nothing changes on Azure.</summary>
    [RelayCommand(CanExecute = nameof(CanForget))]
    private async Task ForgetEntityAsync(EntityRowViewModel? row)
    {
        if (row is not { IsAddedByName: true } || ConnectedProfile is not { } profile)
        {
            return;
        }

        var path = row.Path;
        if (path.Kind == EntityKind.Topic)
        {
            foreach (var sub in Routing.SubscriptionsOf(path.Name))
            {
                await _cache.ForgetAsync(profile.Id, sub.Path).ConfigureAwait(true);
            }
        }

        await _cache.ForgetAsync(profile.Id, path).ConfigureAwait(true);
        Browser.SelectedRow = null;
        Browser.Load(await _cache.LoadAsync(profile.Id).ConfigureAwait(true));
        StatusMessage = $"Took {path} off the list. It still exists on Azure.";
        OnPropertyChanged(nameof(SidebarFootText));
    }

    /// <summary>Opens the diagnostic log.</summary>
    [RelayCommand]
    private Task OpenLogAsync() => _dialogs.OpenLogAsync();
}
