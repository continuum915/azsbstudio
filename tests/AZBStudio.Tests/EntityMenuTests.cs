using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;
using E = AZBStudio.Tests.Fakes.Entities;

namespace AZBStudio.Tests;

/// <summary>The sidebar's right-click menu: commands that act on the row they're given, not only the open entity.</summary>
public sealed class EntityMenuTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeConnectionService _connections = new(E.Queue("orders"), E.Queue("billing"), E.Topic("events"), E.Sub("events", "audit"));

    public void Dispose() => _dir.Dispose();

    private async Task<MainWindowViewModel> ConnectedAsync(ConnectionProfile? profile = null)
    {
        var vm = new MainWindowViewModel(
            new FakeProfileStore(profile ?? new EmulatorProfile { Name = "Local" }), new InMemorySecretStore(), _connections, _dialogs,
            new SqliteEntityCache(id => _dir.File($"{id:N}.db")));
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        return vm;
    }

    private static EntityRowViewModel Row(MainWindowViewModel vm, EntityPath path) => vm.Browser.Find(path)!;

    [Fact]
    public async Task Delete_acts_on_the_row_given_and_leaves_the_open_entity()
    {
        var vm = await ConnectedAsync();
        vm.Navigate(EntityPath.Queue("orders"));

        await vm.DeleteEntityCommand.ExecuteAsync(Row(vm, EntityPath.Queue("billing")));

        Assert.Contains("billing", _dialogs.Confirmations[^1], StringComparison.Ordinal);
        Assert.True(Row(vm, EntityPath.Queue("billing")).IsRemoved);
        Assert.Equal(EntityPath.Queue("orders"), vm.Detail?.Path);
    }

    [Fact]
    public async Task Edit_opens_the_editor_for_the_row_given()
    {
        string? edited = null;
        _dialogs.OnEditEntity = editor =>
        {
            edited = editor.Name;
            return Task.CompletedTask;
        };
        var vm = await ConnectedAsync();
        vm.Navigate(EntityPath.Queue("orders"));

        await vm.EditEntityCommand.ExecuteAsync(Row(vm, EntityPath.Queue("billing")));

        Assert.Equal("billing", edited);
    }

    [Fact]
    public async Task Move_dead_letters_opens_the_dialog_on_the_dead_letter_tab_and_move_all_skips_endpoints()
    {
        var vm = await ConnectedAsync();
        var orders = Row(vm, EntityPath.Queue("orders"));
        Assert.False(vm.MoveAllMessagesCommand.CanExecute(orders));
        Assert.True(vm.MoveDeadLettersCommand.CanExecute(orders));

        var dead = EntityPath.Queue("orders");
        _connections.Messages.Queue(dead, SubQueue.DeadLetter).Add(FakeMessageService.Message(1));
        MoveMessagesViewModel? shown = null;
        _dialogs.OnMoveMessages = d => shown = d;

        await vm.MoveDeadLettersCommand.ExecuteAsync(orders);

        Assert.Equal(EntityTab.DeadLetter, vm.Detail!.SelectedTab.Tab);
        Assert.NotNull(shown);
        Assert.Equal(1, shown.Count);
        Assert.Equal(SubQueue.DeadLetter, shown.SubQueue);
    }

    [Fact]
    public async Task Peek_opens_the_messages_tab_and_peeks_again_when_open()
    {
        var vm = await ConnectedAsync();
        var orders = EntityPath.Queue("orders");
        _connections.Messages.Queue(orders).Add(FakeMessageService.Message(1));
        var row = Row(vm, orders);

        vm.PeekMessagesCommand.Execute(row);
        await WaitAsync(() => vm.Detail?.Messages?.IsLoaded == true);
        Assert.Equal(EntityTab.Messages, vm.Detail!.SelectedTab.Tab);
        Assert.Single(vm.Detail.Messages!.Messages);

        _connections.Messages.Queue(orders).Add(FakeMessageService.Message(2));
        vm.PeekMessagesCommand.Execute(row);
        await WaitAsync(() => vm.Detail.Messages.Messages.Count == 2);
    }

    [Fact]
    public async Task Dead_letter_and_send_open_their_tabs()
    {
        var vm = await ConnectedAsync();
        var row = Row(vm, EntityPath.SubscriptionPath("events", "audit"));

        vm.OpenDeadLetterCommand.Execute(row);
        Assert.Equal(EntityTab.DeadLetter, vm.Detail?.SelectedTab.Tab);

        vm.SendToCommand.Execute(row);
        Assert.Equal(EntityTab.Routing, vm.Detail?.SelectedTab.Tab);
    }

    [Fact]
    public async Task Message_commands_are_off_for_topics_and_purge_for_read_only_profiles()
    {
        var vm = await ConnectedAsync(new AzureProfile { Name = "prod", ReadOnly = true });
        var topic = Row(vm, EntityPath.TopicPath("events"));
        var queue = Row(vm, EntityPath.Queue("orders"));

        Assert.False(vm.PeekMessagesCommand.CanExecute(topic));
        Assert.False(vm.OpenDeadLetterCommand.CanExecute(topic));
        Assert.True(vm.SendToCommand.CanExecute(topic));
        Assert.True(vm.PeekMessagesCommand.CanExecute(queue));
        Assert.False(vm.PurgeMessagesCommand.CanExecute(queue));
        Assert.False(vm.EditEntityCommand.CanExecute(queue));
    }

    [Fact]
    public async Task Purge_shows_its_result_on_the_messages_tab()
    {
        var vm = await ConnectedAsync();
        var orders = EntityPath.Queue("orders");
        _connections.Messages.Queue(orders).AddRange([FakeMessageService.Message(1), FakeMessageService.Message(2)]);

        await vm.PurgeMessagesCommand.ExecuteAsync(Row(vm, orders));

        Assert.Empty(_connections.Messages.Queue(orders));
        Assert.Equal(EntityTab.Messages, vm.Detail?.SelectedTab.Tab);
        Assert.StartsWith("Purged 2", vm.Detail!.Messages!.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Declined_purge_lists_the_messages_instead()
    {
        _dialogs.ConfirmResult = false;
        var vm = await ConnectedAsync();
        var orders = EntityPath.Queue("orders");
        _connections.Messages.Queue(orders).Add(FakeMessageService.Message(1));

        await vm.PurgeMessagesCommand.ExecuteAsync(Row(vm, orders));

        Assert.Single(_connections.Messages.Queue(orders));
        Assert.Single(vm.Detail!.Messages!.Messages);
    }

    [Fact]
    public async Task Copy_puts_the_name_or_path_on_the_clipboard()
    {
        var vm = await ConnectedAsync();
        var sub = Row(vm, EntityPath.SubscriptionPath("events", "audit"));

        await vm.CopyNameCommand.ExecuteAsync(sub);
        await vm.CopyPathCommand.ExecuteAsync(sub);

        Assert.Equal(["audit", "events/subscriptions/audit"], _dialogs.Copied);
    }

    [Fact]
    public async Task Message_lists_show_when_they_were_read()
    {
        var vm = await ConnectedAsync();
        vm.PeekMessagesCommand.Execute(Row(vm, EntityPath.Queue("orders")));
        await WaitAsync(() => vm.Detail?.Messages?.IsLoaded == true);

        Assert.NotNull(vm.Detail!.Messages!.PeekedAt);
        Assert.StartsWith("Peeked ", vm.Detail.Messages.PeekedAtText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Not_found_while_counting_marks_the_row_removed_and_says_so()
    {
        var vm = await ConnectedAsync();
        var row = Row(vm, EntityPath.Queue("billing"));
        _connections.Entities.CountsNotFound.Add(row.Path);

        vm.RowShown(row);
        await WaitAsync(() => row.IsRemoved && vm.StatusMessage is not null, tries: 300);

        Assert.Equal("billing no longer exists, so it's marked removed.", vm.StatusMessage);
    }

    private static async Task WaitAsync(Func<bool> done, int tries = 100)
    {
        for (var i = 0; i < tries && !done(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(done());
    }
}
