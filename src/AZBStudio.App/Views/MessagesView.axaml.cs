using Avalonia.Controls;
using Avalonia.Interactivity;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.App.Views;

public partial class MessagesView : UserControl
{
    /// <summary>Start loading the next batch when the list is scrolled to within this many pixels of its end.</summary>
    private const double LoadMoreThreshold = 240;

    public MessagesView()
    {
        InitializeComponent();
        MessageList.AddHandler(ScrollViewer.ScrollChangedEvent, OnListScrolled, RoutingStrategies.Bubble);
    }

    /// <summary>
    /// Loads the next batch when the list nears its end. This also fires when the list grows or is resized, so a
    /// tall window keeps loading until its list is full or there's nothing more to read.
    /// </summary>
    private void OnListScrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (e.Source is not ScrollViewer scroller || DataContext is not MessagesViewModel vm || !vm.HasMore)
        {
            return;
        }

        var remaining = scroller.Extent.Height - scroller.Offset.Y - scroller.Viewport.Height;
        if (remaining <= LoadMoreThreshold && vm.LoadMoreCommand.CanExecute(null))
        {
            vm.LoadMoreCommand.Execute(null);
        }
    }
}
