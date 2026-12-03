using AZBStudio.Core.Filtering;
using AZBStudio.Core.Navigation;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>
/// The sidebar filter's per-connection saving and the right-click "Hide" commands. The filter itself lives on
/// <see cref="EntityBrowserViewModel"/>; live counts follow it and the routing map ignores it.
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>Hides one entity (a topic hides its subscriptions too).</summary>
    [RelayCommand]
    private void HideEntity(EntityRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        if (Detail?.Path == row.Path || (row.IsTopic && Detail?.Path.Topic == row.Name))
        {
            Detail = null;
        }

        Browser.UpdateViewFilter(f => f.WithHidden(row.Path, hidden: true));
    }

    /// <summary>Shows an entity hidden one by one again. One hidden with its topic is shown by showing the topic.</summary>
    [RelayCommand]
    private void UnhideEntity(EntityRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        if (!Browser.FilterEvaluator.IsHiddenDirectly(row.Path))
        {
            StatusMessage = row.HiddenReason is { } reason ? $"{reason}. Show the topic to show {row.Name}." : null;
            return;
        }

        Browser.UpdateViewFilter(f => f.WithHidden(row.Path, hidden: false));
    }

    /// <summary>Asks for a name pattern, suggested from the row (e.g. "*_error"), and adds it to the filter's excludes.</summary>
    [RelayCommand]
    private async Task ExcludeLikeAsync(EntityRowViewModel? row)
    {
        var suggestion = row is null ? "*_error" : EntityViewFilter.SuggestPattern(row.Name);
        var pattern = await _dialogs.PromptAsync(
            "Exclude names like this",
            "Leave out every entity whose name matches. * matches anything and ? one character; start with re: for a regular expression.",
            "Exclude",
            suggestion).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(pattern))
        {
            Browser.UpdateViewFilter(f => f.WithExclude(pattern));
        }
    }

    private async Task LoadViewFilterAsync(Guid profileId, CancellationToken cancellationToken)
    {
        EntityViewFilter filter;
        try
        {
            filter = await _viewFilters.LoadAsync(profileId, cancellationToken).ConfigureAwait(true);
        }
        catch (IOException)
        {
            filter = EntityViewFilter.Default;
        }
        catch (UnauthorizedAccessException)
        {
            filter = EntityViewFilter.Default;
        }

        Browser.SetViewFilter(filter);
    }

    /// <summary>Saves the changed filter for the connected profile and refreshes live counts, which follow it.</summary>
    private async Task OnViewFilterChangedAsync()
    {
        if (Dashboard is not null && _connection is not null)
        {
            OpenDashboard();
        }

        if (ActiveProfile is not { } profile)
        {
            return;
        }

        try
        {
            await _viewFilters.SaveAsync(profile.Profile.Id, Browser.ViewFilter).ConfigureAwait(true);
        }
        catch (IOException ex)
        {
            StatusMessage = $"Couldn't save the filter: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            StatusMessage = $"Couldn't save the filter: {ex.Message}";
        }
    }

    private async Task LoadLayoutAsync(Guid profileId, CancellationToken cancellationToken)
    {
        SidebarLayout layout;
        try
        {
            layout = await _layouts.LoadAsync(profileId, cancellationToken).ConfigureAwait(true);
        }
        catch (IOException)
        {
            layout = SidebarLayout.Default;
        }
        catch (UnauthorizedAccessException)
        {
            layout = SidebarLayout.Default;
        }

        Browser.SetLayout(layout);
    }

    /// <summary>Saves which sidebar groups are open, and tree or flat, for the connected profile.</summary>
    private async Task OnLayoutChangedAsync()
    {
        if (ActiveProfile is not { } profile)
        {
            return;
        }

        try
        {
            await _layouts.SaveAsync(profile.Profile.Id, Browser.Layout).ConfigureAwait(true);
        }
        catch (IOException ex)
        {
            StatusMessage = $"Couldn't save the sidebar layout: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            StatusMessage = $"Couldn't save the sidebar layout: {ex.Message}";
        }
    }
}
