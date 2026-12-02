using System.Collections.ObjectModel;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Visibility;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>
/// Hiding entities: one by one from the sidebar's context menu, by name pattern, or every MassTransit
/// _error and _skipped queue at once. Rules are kept per profile and apply to the sidebar, search,
/// live counts and the routing map. Nothing changes in the namespace.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private bool _applyingHideRules;

    /// <summary>The hide panel's "Hide MassTransit _error and _skipped queues" box.</summary>
    [ObservableProperty]
    public partial bool HideMassTransitSideQueues { get; set; }

    /// <summary>The hide panel's patterns box, one pattern per line. Applied with <see cref="ApplyHidePatternsCommand"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HidePatternsChanged))]
    public partial string HidePatternsText { get; set; } = string.Empty;

    /// <summary>Patterns that hide nothing because they aren't valid regular expressions.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHidePatternProblem))]
    public partial string? HidePatternProblem { get; set; }

    public bool HasHidePatternProblem => HidePatternProblem is not null;

    /// <summary>The patterns box differs from the patterns in force.</summary>
    public bool HidePatternsChanged =>
        !HiddenEntityRules.ParsePatterns(HidePatternsText).SequenceEqual(Browser.Hide.Rules.Patterns, StringComparer.Ordinal);

    /// <summary>Entities hidden one by one, listed in the hide panel so each can be shown again.</summary>
    public ObservableCollection<string> HiddenPaths { get; } = [];

    public bool HasHiddenPaths => HiddenPaths.Count > 0;

    partial void OnHideMassTransitSideQueuesChanged(bool value)
    {
        if (!_applyingHideRules)
        {
            _ = UpdateHideRulesAsync(Browser.Hide.Rules with { HideMassTransitSideQueues = value });
        }
    }

    [RelayCommand]
    private Task ApplyHidePatternsAsync() =>
        UpdateHideRulesAsync(Browser.Hide.Rules with { Patterns = HiddenEntityRules.ParsePatterns(HidePatternsText) });

    /// <summary>Hides one entity (a topic hides its subscriptions too).</summary>
    [RelayCommand]
    private Task HideEntityAsync(EntityRowViewModel? row)
    {
        if (row is null)
        {
            return Task.CompletedTask;
        }

        if (Detail?.Path == row.Path || (Detail?.Path is { Kind: EntityKind.Subscription } sub && row.IsTopic && sub.Topic == row.Name))
        {
            Detail = null;
        }

        return UpdateHideRulesAsync(Browser.Hide.Rules.WithPath(row.Path, hidden: true));
    }

    /// <summary>Shows an entity again. One hidden by a pattern or the MassTransit box can't be shown on its own.</summary>
    [RelayCommand]
    private Task UnhideEntityAsync(EntityRowViewModel? row)
    {
        if (row is null)
        {
            return Task.CompletedTask;
        }

        if (!Browser.Hide.IsHiddenDirectly(row.Path))
        {
            StatusMessage = row.HiddenReason is { } reason
                ? $"{row.FullPath} is hidden because: {reason}. Change that in Hide rules to show it."
                : null;
            return Task.CompletedTask;
        }

        return UpdateHideRulesAsync(Browser.Hide.Rules.WithPath(row.Path, hidden: false));
    }

    /// <summary>Shows again an entity hidden one by one, from the hide panel's list.</summary>
    [RelayCommand]
    private Task UnhidePathAsync(string? path) =>
        path is null
            ? Task.CompletedTask
            : UpdateHideRulesAsync(Browser.Hide.Rules with { Paths = [.. Browser.Hide.Rules.Paths.Where(p => p != path)] });

    /// <summary>Asks for a name pattern, suggested from the row (e.g. "*_error"), and hides everything it matches.</summary>
    [RelayCommand]
    private async Task HideLikeAsync(EntityRowViewModel? row)
    {
        var suggestion = row is null ? "*_error" : HiddenEntityRules.SuggestPattern(row.Name);
        var pattern = await _dialogs.PromptAsync(
            "Hide by name",
            "Hide every entity whose name matches. * matches anything and ? one character; start with re: for a regular expression.",
            "Hide",
            suggestion).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return;
        }

        await UpdateHideRulesAsync(Browser.Hide.Rules.WithPattern(pattern)).ConfigureAwait(true);
    }

    /// <summary>Clears every hide rule for this profile.</summary>
    [RelayCommand]
    private Task ClearHideRulesAsync() => UpdateHideRulesAsync(HiddenEntityRules.None);

    private async Task LoadHideRulesAsync(Guid profileId, CancellationToken cancellationToken)
    {
        HiddenEntityRules rules;
        try
        {
            rules = await _hiddenEntities.LoadAsync(profileId, cancellationToken).ConfigureAwait(true);
        }
        catch (IOException)
        {
            rules = HiddenEntityRules.None;
        }
        catch (UnauthorizedAccessException)
        {
            rules = HiddenEntityRules.None;
        }

        ShowHideRules(rules);
    }

    /// <summary>Applies new rules everywhere and saves them for the connected profile.</summary>
    internal async Task UpdateHideRulesAsync(HiddenEntityRules rules)
    {
        ShowHideRules(rules);
        if (ActiveProfile is { } profile)
        {
            try
            {
                await _hiddenEntities.SaveAsync(profile.Profile.Id, rules).ConfigureAwait(true);
            }
            catch (IOException ex)
            {
                StatusMessage = $"Couldn't save hide rules: {ex.Message}";
            }
            catch (UnauthorizedAccessException ex)
            {
                StatusMessage = $"Couldn't save hide rules: {ex.Message}";
            }
        }
    }

    private void ShowHideRules(HiddenEntityRules rules)
    {
        _applyingHideRules = true;
        try
        {
            Browser.SetHideRules(rules);
            HideMassTransitSideQueues = rules.HideMassTransitSideQueues;
            HidePatternsText = string.Join(Environment.NewLine, rules.Patterns);
            HidePatternProblem = Browser.Hide.InvalidPatterns.Count == 0
                ? null
                : $"Not valid, so hiding nothing: {string.Join(", ", Browser.Hide.InvalidPatterns)}";
            HiddenPaths.Clear();
            foreach (var path in rules.Paths.Order(StringComparer.OrdinalIgnoreCase))
            {
                HiddenPaths.Add(path);
            }

            OnPropertyChanged(nameof(HasHiddenPaths));
            OnPropertyChanged(nameof(HidePatternsChanged));
        }
        finally
        {
            _applyingHideRules = false;
        }

        RefreshHiddenViews();
    }

    /// <summary>The routing map and live counts leave hidden entities out, so rebuild them when that changes.</summary>
    private void RefreshHiddenViews()
    {
        RebuildRouting();
        if (Dashboard is not null && _connection is not null)
        {
            OpenDashboard();
        }
    }
}
