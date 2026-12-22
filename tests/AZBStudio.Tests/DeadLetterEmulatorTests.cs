using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.ServiceBus;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

/// <summary>
/// Dead-letter tools, search, resend and live counts against a running emulator.
/// Skipped unless AZBSTUDIO_EMULATOR=1.
/// </summary>
[Collection("emulator")]
public sealed class DeadLetterEmulatorTests : IAsyncLifetime
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    /// <summary>A queue of its own, so other emulator tests' messages never land in it.</summary>
    private readonly EntityPath _queue = EntityPath.Queue("dlt-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly EmulatorProfile _profile = new() { Name = "Local emulator" };
    private IProfileConnection? _connection;

    private IProfileConnection Connection => _connection!;

    private IMessageService Messages => Connection.Messages;

    public async ValueTask InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("AZBSTUDIO_EMULATOR") != "1")
        {
            return;
        }

        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(_profile.SecretKey, DefaultProfiles.EmulatorDefaultSasKey, Ct);
        _connection = await new ServiceBusConnectionService(new ServiceBusClientFactory(secrets)).ConnectAsync(_profile, Ct);
        await Connection.Entities.CreateAsync(EntityDescriptor.From(_queue, new QueueSettings { MaxDeliveryCount = 10 }), Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await Connection.Entities.DeleteAsync(_queue, Ct);
            await _connection.DisposeAsync();
        }
    }

    private static void RequireEmulator()
    {
        if (Environment.GetEnvironmentVariable("AZBSTUDIO_EMULATOR") != "1")
        {
            Assert.Skip("Set AZBSTUDIO_EMULATOR=1 with the emulator running to run this test.");
        }
    }

    /// <summary>Sends <paramref name="count"/> messages and dead-letters them all.</summary>
    private async Task<List<ServiceBusMessageView>> DeadLetterAsync(int count)
    {
        var outgoing = Enumerable.Range(1, count).Select(i => new OutgoingMessage(Encoding.UTF8.GetBytes($$"""{"n":{{i}}}"""))
        {
            Subject = i % 2 == 0 ? "Even" : "Odd",
            ContentType = "application/json",
            ApplicationProperties = new Dictionary<string, object?> { ["n"] = (long)i },
        }).ToList();
        foreach (var chunk in outgoing.Chunk(100))
        {
            await Messages.SendAsync(_queue, chunk, Ct);
        }

        // The emulator sometimes hands out a fresh queue's messages a few seconds late, so allow a few empty receives.
        var settled = 0;
        var empty = 0;
        while (settled < count)
        {
            var locked = await Messages.ReceiveAsync(_queue, SubQueue.None, ReceiveMode.PeekLock, 100, TimeSpan.FromSeconds(5), Ct);
            empty = locked.Count == 0 ? empty + 1 : 0;
            Assert.True(empty < 6, $"Only {settled} of {count} messages arrived.");
            foreach (var m in locked)
            {
                await Messages.SettleAsync(m, SettleAction.DeadLetter, Ct);
            }

            settled += locked.Count;
        }

        return await PeekAllAsync(SubQueue.DeadLetter);
    }

    private async Task<List<ServiceBusMessageView>> PeekAllAsync(SubQueue subQueue)
    {
        var all = new List<ServiceBusMessageView>();
        long? from = null;
        while (true)
        {
            var page = await Messages.PeekAsync(_queue, subQueue, from, 250, Ct);
            if (page.Count == 0)
            {
                return all;
            }

            all.AddRange(page);
            from = page.Max(m => m.SequenceNumber) + 1;
        }
    }

    [Fact]
    public async Task Resubmit_with_edit_and_delete_reach_past_the_first_batch()
    {
        RequireEmulator();
        var dead = await DeadLetterAsync(300);
        Assert.Equal(300, dead.Count);

        // The last two are beyond the first 250 the scan receives, so the earlier ones must stay locked meanwhile.
        var lastTwo = dead.OrderBy(m => m.SequenceNumber).TakeLast(2).Select(m => m.SequenceNumber).ToList();
        var progress = new List<int>();
        var moved = await Messages.MoveAsync(_queue, SubQueue.DeadLetter, lastTwo, _queue, TransferOptions.WithEdit(new MessageEdit
        {
            Subject = "Fixed",
            SetProperties = new Dictionary<string, object?> { ["fixed"] = true },
            RemoveProperties = ["n"],
            NewMessageId = true,
        }), new SyncProgress(progress.Add), Ct);
        Assert.Equal(2, moved.Done);
        Assert.True(moved.Succeeded);
        Assert.Equal(2, progress[^1]);

        var active = await PeekAllAsync(SubQueue.None);
        Assert.Equal(2, active.Count);
        Assert.All(active, m =>
        {
            Assert.Equal("Fixed", m.Subject);
            Assert.Equal(true, m.ApplicationProperties["fixed"]);
            Assert.False(m.ApplicationProperties.ContainsKey("n"));
            Assert.False(m.ApplicationProperties.ContainsKey("DeadLetterReason"));
        });

        var remaining = await PeekAllAsync(SubQueue.DeadLetter);
        Assert.Equal(298, remaining.Count);

        // Delete three from the middle; nothing else is touched.
        var three = remaining.Skip(140).Take(3).Select(m => m.SequenceNumber).ToList();
        Assert.Equal(3, await Messages.DeleteAsync(_queue, SubQueue.DeadLetter, three, cancellationToken: Ct));
        remaining = await PeekAllAsync(SubQueue.DeadLetter);
        Assert.Equal(295, remaining.Count);
        Assert.DoesNotContain(remaining, m => three.Contains(m.SequenceNumber));

        // Asking for messages that are gone returns what was found.
        Assert.Equal(0, await Messages.DeleteAsync(_queue, SubQueue.DeadLetter, three, cancellationToken: Ct));
    }

    [Fact]
    public async Task View_model_resubmit_all_search_export_and_resend()
    {
        RequireEmulator();
        await DeadLetterAsync(120);
        var dialogs = new FakeDialogService();
        var dlq = new MessagesViewModel(_queue, SubQueue.DeadLetter, Messages, _profile, dialogs);
        await dlq.PeekCommand.ExecuteAsync(null);
        Assert.Equal(MessagesViewModel.PageSize, dlq.Messages.Count);

        // Search covers the whole dead-letter queue once it's all read.
        dlq.FilterText = "subject=Even n>100";
        await dlq.SearchAllCommand.ExecuteAsync(null);
        Assert.Equal(120, dlq.LoadedCount);
        Assert.Equal(10, dlq.Messages.Count);

        using var dir = new TempDir();
        Directory.CreateDirectory(dir.Path);
        dialogs.SaveFile = dir.File("export.json");
        await dlq.ExportCommand.ExecuteAsync(null);
        Assert.Contains("\"count\": 10", await File.ReadAllTextAsync(dialogs.SaveFile, Ct), StringComparison.Ordinal);

        dlq.ClearFilterCommand.Execute(null);
        await dlq.ResubmitAllCommand.ExecuteAsync(null);
        Assert.Equal("Resubmitted 120 messages.", dlq.Status);
        Assert.Empty(await PeekAllAsync(SubQueue.DeadLetter));
        Assert.Equal(120, (await PeekAllAsync(SubQueue.None)).Count);

        // Resend copies a message without removing it.
        var active = new MessagesViewModel(_queue, SubQueue.None, Messages, _profile, dialogs);
        await active.PeekCommand.ExecuteAsync(null);
        active.Messages[0].IsChecked = true;
        active.Messages[1].IsChecked = true;
        await active.ResendCommand.ExecuteAsync(null);
        Assert.False(active.StatusIsError, active.Status);
        Assert.Equal(122, (await PeekAllAsync(SubQueue.None)).Count);
    }

    [Fact]
    public async Task Dashboard_reads_live_counts_and_flags_new_dead_letters()
    {
        RequireEmulator();
        var row = new EntityRowViewModel(new CachedEntity(new EntityDescriptor(_queue, "{}"), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));
        using var dashboard = new DashboardViewModel([row], Connection.Entities.GetRuntimeCountsAsync, profile: _profile);
        await dashboard.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(0, dashboard.TotalDeadLetter);

        await DeadLetterAsync(5);
        await dashboard.RefreshCommand.ExecuteAsync(null);

        var dashRow = Assert.Single(dashboard.Rows);
        Assert.Equal(5, dashRow.Counts!.DeadLetter);
        Assert.True(dashRow.IsDeadLetterSpike);
        Assert.Equal("5 new dead letters", dashRow.Spike);
    }

    private sealed class SyncProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}
