using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public sealed class MessagesViewModelTests : IAsyncDisposable
{
    private static readonly EntityPath Orders = EntityPath.Queue("orders");
    private readonly FakeMessageService _service = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly EmulatorProfile _profile = new() { Name = "Local emulator" };

    public ValueTask DisposeAsync() => _service.DisposeAsync();

    private MessagesViewModel Create(SubQueue subQueue = SubQueue.None, ConnectionProfile? profile = null) =>
        new(Orders, subQueue, _service, profile ?? _profile, _dialogs);

    [Fact]
    public async Task Peek_pages_and_selects_the_first_message()
    {
        _service.Queue(Orders).AddRange(Enumerable.Range(1, 60).Select(i => FakeMessageService.Message(i, "OrderPlaced", """{"id":1}""")));
        var vm = Create();

        await vm.PeekCommand.ExecuteAsync(null);
        Assert.Equal(MessagesViewModel.PageSize, vm.Messages.Count);
        Assert.True(vm.HasMore);
        Assert.Equal(1, vm.SelectedMessage?.SequenceNumber);
        Assert.Contains("\n", vm.SelectedBody, StringComparison.Ordinal); // pretty-printed JSON
        Assert.Contains(vm.SelectedProperties, p => p.Name == "Subject" && p.Value == "OrderPlaced");

        await vm.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(60, vm.Messages.Count);
        Assert.False(vm.HasMore);
    }

    [Fact]
    public async Task Empty_queue_says_so()
    {
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        Assert.True(vm.IsEmpty);
        Assert.Equal("No active messages.", vm.EmptyText);
    }

    [Fact]
    public async Task Receive_locks_then_complete_confirms_and_removes()
    {
        _service.Queue(Orders).AddRange([FakeMessageService.Message(1), FakeMessageService.Message(2)]);
        var vm = Create();

        await vm.ReceiveCommand.ExecuteAsync(null);
        Assert.All(vm.Messages, m => Assert.True(m.IsLocked));

        await vm.CompleteCommand.ExecuteAsync(vm.Messages[0]);
        Assert.Contains("orders on Local emulator", Assert.Single(_dialogs.Confirmations), StringComparison.Ordinal);
        Assert.Equal([(1L, SettleAction.Complete)], _service.Settled);
        Assert.Single(vm.Messages);

        await vm.AbandonCommand.ExecuteAsync(vm.Messages[0]);
        Assert.Equal(SettleAction.Abandon, _service.Settled[^1].Action);
        Assert.Empty(vm.Messages);
    }

    [Fact]
    public async Task Declined_confirmation_does_nothing()
    {
        _service.Queue(Orders).Add(FakeMessageService.Message(1));
        _dialogs.ConfirmResult = false;
        var vm = Create();
        await vm.PurgeCommand.ExecuteAsync(null);
        Assert.Single(_service.Queue(Orders));
    }

    [Fact]
    public async Task Resubmit_sends_checked_dead_letters_back()
    {
        var dlq = _service.Queue(Orders, SubQueue.DeadLetter);
        dlq.AddRange([FakeMessageService.Message(5, reason: "MaxDeliveryCountExceeded"), FakeMessageService.Message(6), FakeMessageService.Message(7)]);
        var vm = Create(SubQueue.DeadLetter);
        await vm.PeekCommand.ExecuteAsync(null);
        Assert.False(vm.ResubmitCommand.CanExecute(null));
        Assert.True(vm.Messages[0].HasDeadLetterReason);

        vm.Messages[0].IsChecked = true;
        vm.Messages[2].IsChecked = true;
        Assert.Equal("Resubmit 2", vm.ResubmitLabel);
        Assert.True(vm.ResubmitCommand.CanExecute(null));

        await vm.ResubmitCommand.ExecuteAsync(null);
        Assert.Contains("dead-letter queue of orders", _dialogs.Confirmations[0], StringComparison.Ordinal);
        Assert.Equal("Resubmitted 2 messages.", vm.Status);
        Assert.Equal([6L], vm.Messages.Select(m => m.SequenceNumber));
        Assert.Equal([5L, 7L], _service.Queue(Orders).Select(m => m.SequenceNumber));
    }

    [Fact]
    public async Task Purge_on_azure_requires_typing_the_name()
    {
        _service.Queue(Orders).AddRange([FakeMessageService.Message(1), FakeMessageService.Message(2)]);
        string? typed = null;
        var dialogs = new RecordingDialogs(t => typed = t);
        var vm = new MessagesViewModel(Orders, SubQueue.None, _service, new AzureProfile { Name = "contoso-prod" }, dialogs);

        await vm.PurgeCommand.ExecuteAsync(null);

        Assert.Equal("orders", typed);
        Assert.Equal("Purged 2 messages from orders.", vm.Status);
        Assert.Empty(_service.Queue(Orders));
    }

    [Fact]
    public void Read_only_profiles_can_peek_but_not_change()
    {
        var vm = Create(profile: new AzureProfile { Name = "prod", ReadOnly = true });
        Assert.True(vm.PeekCommand.CanExecute(null));
        Assert.False(vm.ReceiveCommand.CanExecute(null));
        Assert.False(vm.PurgeCommand.CanExecute(null));
        Assert.NotNull(vm.ModifyDisabledReason);
    }

    [Fact]
    public void Binary_bodies_are_not_decoded()
    {
        Assert.Equal("(3 bytes of binary data)", MessagesViewModel.BodyText(new byte[] { 0xff, 0xfe, 0xfd }));
        Assert.Equal("plain", MessagesViewModel.PrettyBody("plain"u8.ToArray()));
    }

    [Fact]
    public async Task Opening_the_messages_tab_peeks_once()
    {
        _service.Queue(Orders).Add(FakeMessageService.Message(1));
        var row = new EntityRowViewModel(new CachedEntity(new EntityDescriptor(Orders, "{}"), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));
        var detail = new EntityDetailViewModel(row, null, _profile, null, _service, _dialogs);
        Assert.False(detail.Messages!.IsLoaded);

        detail.SelectedTab = detail.Tabs.Single(t => t.Tab == EntityTab.Messages);
        await Task.Yield();
        Assert.True(detail.Messages.IsLoaded);
        Assert.Single(detail.Messages.Messages);
    }

    private sealed class RecordingDialogs(Action<string?> onTyped) : Core.Services.IDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, string? typedConfirmation = null)
        {
            onTyped(typedConfirmation);
            return Task.FromResult(true);
        }

        public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;

        public Task EditProfileAsync(ProfileEditorViewModel editor) => Task.CompletedTask;

        public Task EditEntityAsync(EntityEditorViewModel editor) => Task.CompletedTask;

        public Task<string?> PickFileAsync(string title, string filterName, string pattern) => Task.FromResult<string?>(null);

        public Task<string?> PickSaveFileAsync(string title, string suggestedName, string filterName, string pattern) => Task.FromResult<string?>(null);

        public Task<string?> PromptAsync(string title, string message, string confirmLabel, string initialText) => Task.FromResult<string?>(null);

        public Task EditMessageAsync(MessageEditorViewModel editor) => Task.CompletedTask;
    }
}
