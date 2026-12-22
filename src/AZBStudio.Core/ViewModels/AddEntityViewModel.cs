using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>
/// Adds an existing queue, topic or subscription to the list by name, for keys and accounts that can't list the
/// namespace. Nothing is created on Azure.
/// </summary>
public sealed partial class AddEntityViewModel : ViewModelBase
{
    private readonly Func<EntityPath, bool> _exists;
    private readonly Func<EntityPath, CancellationToken, Task> _check;
    private readonly ConnectionProfile? _profile;

    /// <param name="exists">Whether the list already has an entity.</param>
    /// <param name="check">Reads the entity without changing it; throws when it can't.</param>
    /// <param name="name">A name to start with, such as the entity a key is for.</param>
    public AddEntityViewModel(Func<EntityPath, bool> exists, Func<EntityPath, CancellationToken, Task> check, ConnectionProfile? profile, string? name = null)
    {
        _exists = exists;
        _check = check;
        _profile = profile;
        Name = name ?? string.Empty;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQueue), nameof(IsTopic), nameof(IsSubscription), nameof(HoldsMessages), nameof(NameLabel), nameof(Problem))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial EntityKind Kind { get; set; } = EntityKind.Queue;

    public bool IsQueue
    {
        get => Kind == EntityKind.Queue;
        set => Choose(value, EntityKind.Queue);
    }

    public bool IsTopic
    {
        get => Kind == EntityKind.Topic;
        set => Choose(value, EntityKind.Topic);
    }

    public bool IsSubscription
    {
        get => Kind == EntityKind.Subscription;
        set => Choose(value, EntityKind.Subscription);
    }

    public bool HoldsMessages => Kind != EntityKind.Topic;

    public string NameLabel => Kind switch
    {
        EntityKind.Queue => "Queue name",
        EntityKind.Topic => "Topic name",
        _ => "Subscription name",
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Problem))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial string Name { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Problem))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial string Topic { get; set; } = string.Empty;

    /// <summary>Said by the user, because only the entity's description tells.</summary>
    [ObservableProperty]
    public partial bool RequiresSession { get; set; }

    /// <summary>What the check found wrong.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; set; }

    public bool HasError => Error is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial bool IsChecking { get; set; }

    /// <summary>The first thing that stops adding, or null.</summary>
    public string? Problem
    {
        get
        {
            if (IsSubscription && string.IsNullOrWhiteSpace(Topic))
            {
                return "Enter the topic the subscription is on.";
            }

            if (string.IsNullOrWhiteSpace(Name))
            {
                return "Enter the exact name.";
            }

            return _exists(Path) ? $"{Path} is already in the list." : null;
        }
    }

    public EntityPath Path => Kind switch
    {
        EntityKind.Queue => EntityPath.Queue(Name.Trim()),
        EntityKind.Topic => EntityPath.TopicPath(Name.Trim()),
        _ => EntityPath.SubscriptionPath(Topic.Trim(), Name.Trim()),
    };

    public bool Saved { get; private set; }

    /// <summary>What to add: the entity, and the topic of a subscription.</summary>
    public IReadOnlyList<EntityDescriptor> Result { get; private set; } = [];

    /// <summary>Set when it was added although this key can't read it, which is fine for sending.</summary>
    public string? Note { get; private set; }

    public event EventHandler? CloseRequested;

    private void Choose(bool chosen, EntityKind kind)
    {
        if (chosen)
        {
            Kind = kind;
        }
    }

    private bool CanAdd() => Problem is null && !IsChecking;

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task AddAsync(CancellationToken cancellationToken)
    {
        Error = null;
        IsChecking = true;
        try
        {
            // A topic can't be read, so a wrong name only shows up when something is sent to it.
            if (HoldsMessages)
            {
                await _check(Path, cancellationToken).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
#pragma warning disable CA1031 // Shown in the dialog.
        catch (Exception ex)
        {
            var text = ErrorMessages.Describe(ex, _profile);
            if (ServiceErrors.Classify(ex) is var kind and not ServiceErrorKind.AccessDenied)
            {
                Error = kind == ServiceErrorKind.NotFound ? $"There's no {(IsQueue ? "queue" : "subscription")} called {Path}. Check the name." : text;
                return;
            }

            Note = $"Its messages can't be read. {text}";
        }
#pragma warning restore CA1031
        finally
        {
            IsChecking = false;
        }

        Result = Build();
        Saved = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private List<EntityDescriptor> Build()
    {
        switch (Kind)
        {
            case EntityKind.Queue:
                return [EntityDescriptor.From(Path, new QueueSettings { AddedByName = true, RequiresSession = RequiresSession })];
            case EntityKind.Topic:
                return [EntityDescriptor.From(Path, new TopicSettings { AddedByName = true })];
            default:
                var result = new List<EntityDescriptor> { EntityDescriptor.From(Path, new SubscriptionSettings { AddedByName = true, RequiresSession = RequiresSession }) };
                var topic = EntityPath.TopicPath(Topic.Trim());
                if (!_exists(topic))
                {
                    result.Insert(0, EntityDescriptor.From(topic, new TopicSettings { AddedByName = true }));
                }

                return result;
        }
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, EventArgs.Empty);
}
