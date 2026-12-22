using System.Text;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.ViewModels;
using AZBStudio.ServiceBus;
using AZBStudio.Tests.Fakes;
using Azure.Messaging.ServiceBus;

namespace AZBStudio.Tests;

/// <summary>Copy-first moving and copying: batch failures, partial sends, stops, and what a copy keeps.</summary>
public sealed class MessageTransferTests
{
    private sealed class Broker
    {
        public List<long> Sent { get; } = [];
        public List<long> Completed { get; } = [];
        public List<long> Abandoned { get; } = [];
        public Func<long[], Exception?> SendFails { get; set; } = _ => null;
        public Func<long, Exception?> CompleteFails { get; set; } = _ => null;
        public int SendCalls { get; private set; }

        public TransferRunner<long> Runner(bool move = true) => new(
            (batch, _) =>
            {
                SendCalls++;
                if (SendFails([.. batch]) is { } error)
                {
                    return Task.FromException(error);
                }

                Sent.AddRange(batch);
                return Task.CompletedTask;
            },
            move ? m => CompleteFails(m) is { } e ? Task.FromException(e) : Record(Completed, m) : null,
            move ? m => Record(Abandoned, m) : null,
            m => m,
            ex => ex is ArgumentException ? TransferErrorKind.Message : TransferErrorKind.Target);

        private static Task Record(List<long> list, long m)
        {
            lock (list)
            {
                list.Add(m);
            }

            return Task.CompletedTask;
        }
    }

    private static long[] Range(int n) => [.. Enumerable.Range(1, n).Select(i => (long)i)];

    [Fact]
    public async Task Copies_are_sent_before_originals_are_completed_in_batches_of_100()
    {
        var broker = new Broker();
        var runner = broker.Runner();
        var progress = new List<int>();

        await runner.RunAsync(Range(250), new SyncProgress(progress.Add), CancellationToken.None);

        Assert.Equal(3, broker.SendCalls);
        Assert.Equal(250, broker.Sent.Count);
        Assert.Equal(250, broker.Completed.Count);
        Assert.Equal([100, 200, 250], progress);
        Assert.True(runner.Result().Succeeded);
    }

    [Fact]
    public async Task A_target_error_completes_nothing_abandons_everything_and_stops()
    {
        var broker = new Broker { SendFails = _ => new InvalidOperationException("Entity is disabled") };
        var runner = broker.Runner();

        await runner.RunAsync(Range(150), null, CancellationToken.None);

        Assert.Empty(broker.Completed);
        Assert.Equal(150, broker.Abandoned.Count);
        Assert.Equal(1, broker.SendCalls);
        var result = runner.Result();
        Assert.Equal("Entity is disabled", result.StoppedReason);
        Assert.Equal(100, result.Count(TransferProblem.SendFailed));
        Assert.Equal(0, result.Done);
    }

    [Fact]
    public async Task A_message_error_isolates_the_bad_message_and_moves_the_rest()
    {
        var broker = new Broker { SendFails = batch => batch.Contains(3) ? new ArgumentException("Message too large") : null };
        var runner = broker.Runner();

        await runner.RunAsync(Range(5), null, CancellationToken.None);

        Assert.Equal([1L, 2L, 4L, 5L], broker.Completed.Order());
        Assert.Equal([3L], broker.Abandoned);
        var failure = Assert.Single(runner.Result().Failures);
        Assert.Equal(new TransferFailure(3, TransferProblem.SendFailed, "Message too large"), failure);
        Assert.Null(runner.StoppedReason);
        Assert.Equal(4, runner.Done);
    }

    [Fact]
    public async Task A_partial_send_settles_what_went_and_retries_the_rest()
    {
        var first = true;
        var broker = new Broker
        {
            SendFails = batch =>
            {
                if (!first || batch.Length < 3)
                {
                    return null;
                }

                first = false;
                return new PartialSendException(2, new ArgumentException("bad"));
            },
        };
        var runner = broker.Runner();

        await runner.RunAsync(Range(4), null, CancellationToken.None);

        // 1 and 2 went in the first broker batch; 3 and 4 are tried again one at a time and go too.
        Assert.Equal([1L, 2L, 3L, 4L], broker.Completed.Order());
        Assert.Equal(4, runner.Done);
        Assert.Empty(broker.Abandoned);
    }

    [Fact]
    public async Task A_failed_complete_is_reported_as_in_both_places()
    {
        var broker = new Broker { CompleteFails = m => m == 2 ? new InvalidOperationException("Lock lost") : null };
        var runner = broker.Runner();

        await runner.RunAsync(Range(3), null, CancellationToken.None);

        var failure = Assert.Single(runner.Result().Failures);
        Assert.Equal(TransferProblem.CopiedNotRemoved, failure.Problem);
        Assert.Equal(2, failure.SequenceNumber);
        Assert.Equal(2, runner.Done);
        Assert.Contains(2L, broker.Sent);
    }

    [Fact]
    public async Task Stopping_between_batches_finishes_the_batch_sent_and_releases_the_rest()
    {
        using var stop = new CancellationTokenSource();
        var broker = new Broker();
        var runner = broker.Runner();
        var progress = new SyncProgress(n =>
        {
            if (n == 100)
            {
                stop.Cancel();
            }
        });

        await runner.RunAsync(Range(250), progress, stop.Token);

        Assert.Equal(100, broker.Completed.Count);
        Assert.Equal(150, broker.Abandoned.Count);
        var result = runner.Result();
        Assert.True(result.Cancelled);
        Assert.Equal(100, result.Done);
    }

    [Fact]
    public async Task A_copy_never_completes_or_abandons()
    {
        var broker = new Broker { SendFails = batch => batch.Contains(2) ? new ArgumentException("bad") : null };
        var runner = broker.Runner(move: false);

        await runner.RunAsync(Range(3), null, CancellationToken.None);

        Assert.Equal(2, runner.Done);
        Assert.Empty(broker.Completed);
        Assert.Empty(broker.Abandoned);
        Assert.Equal([1L, 3L], broker.Sent.Order());
    }

    [Fact]
    public void Not_found_messages_are_listed_in_the_result()
    {
        var runner = new Broker().Runner();
        var result = runner.Result([7, 8]);
        Assert.Equal(2, result.Count(TransferProblem.NotFound));
        Assert.False(result.Succeeded);
    }

    [Fact]
    public void Send_errors_are_sorted_into_target_and_message_problems()
    {
        Assert.Equal(TransferErrorKind.Message, ServiceBusMessageService.Classify(new ServiceBusException("big", ServiceBusFailureReason.MessageSizeExceeded)));
        Assert.Equal(TransferErrorKind.Target, ServiceBusMessageService.Classify(new ServiceBusException("gone", ServiceBusFailureReason.MessagingEntityNotFound)));
        Assert.Equal(TransferErrorKind.Target, ServiceBusMessageService.Classify(new ServiceBusException("full", ServiceBusFailureReason.QuotaExceeded)));
        Assert.Equal(TransferErrorKind.Target, ServiceBusMessageService.Classify(new UnauthorizedAccessException("no")));
        Assert.Equal(TransferErrorKind.Message, ServiceBusMessageService.Classify(new InvalidOperationException("needs a session")));
        Assert.Equal(TransferErrorKind.Target, ServiceBusMessageService.Classify(new TimeoutException()));
    }

    private static ServiceBusReceivedMessage Received(IDictionary<string, object> properties, string? sessionId = null, string? partitionKey = null) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromString("{\"id\":1}"),
            messageId: "m1",
            partitionKey: partitionKey,
            sessionId: sessionId,
            replyTo: "replies",
            timeToLive: TimeSpan.FromHours(2),
            correlationId: "c1",
            subject: "OrderSubmitted",
            contentType: "application/json",
            properties: properties,
            sequenceNumber: 42,
            deliveryCount: 3,
            scheduledEnqueueTime: DateTimeOffset.UnixEpoch.AddDays(1));

    [Fact]
    public void A_transfer_copy_keeps_what_the_producer_set_and_drops_what_failure_added()
    {
        var received = Received(new Dictionary<string, object>
        {
            ["DeadLetterReason"] = "MaxDeliveryCountExceeded",
            ["DeadLetterErrorDescription"] = "Too many",
            ["MT-Fault-Message"] = "boom",
            ["MT-Reason"] = "fault",
            ["MT-Redelivery-Count"] = 2,
            ["tenant"] = "a",
            ["attempt"] = 3,
        });

        var kept = ServiceBusMessageService.CloneForTransfer(received);
        Assert.Equal("m1", kept.MessageId);
        Assert.Equal("c1", kept.CorrelationId);
        Assert.Equal("OrderSubmitted", kept.Subject);
        Assert.Equal("replies", kept.ReplyTo);
        Assert.Equal(TimeSpan.FromHours(2), kept.TimeToLive);
        Assert.Equal("{\"id\":1}", kept.Body.ToString());
        Assert.Equal(default, kept.ScheduledEnqueueTime);
        Assert.Equal(3, kept.ApplicationProperties["attempt"]);
        Assert.False(kept.ApplicationProperties.ContainsKey("DeadLetterReason"));
        Assert.False(kept.ApplicationProperties.ContainsKey("DeadLetterErrorDescription"));
        Assert.Equal("boom", kept.ApplicationProperties["MT-Fault-Message"]);

        var cleaned = ServiceBusMessageService.CloneForTransfer(received, new TransferOptions { DropMassTransitFaultHeaders = true });
        Assert.Equal(["attempt", "tenant"], cleaned.ApplicationProperties.Keys.Order());
    }

    [Fact]
    public void A_transfer_copy_drops_the_partition_key_but_keeps_the_session()
    {
        var copy = ServiceBusMessageService.CloneForTransfer(Received(new Dictionary<string, object>(), partitionKey: "p7"));
        Assert.Null(copy.PartitionKey);

        var session = ServiceBusMessageService.CloneForTransfer(Received(new Dictionary<string, object>(), sessionId: "s1", partitionKey: "s1"),
            TransferOptions.WithEdit(new MessageEdit { SessionId = "s2" }));
        Assert.Equal("s2", session.SessionId);
        Assert.True(session.PartitionKey is null or "s2");
    }

    [Fact]
    public void A_copy_from_a_loaded_row_carries_reply_to_and_time_to_live()
    {
        var row = FakeMessageService.Message(5) with
        {
            ReplyTo = "replies",
            ReplyToSessionId = "rs",
            To = "orders",
            TimeToLive = TimeSpan.FromMinutes(30),
            ScheduledEnqueueTime = DateTimeOffset.UnixEpoch,
            ApplicationProperties = new Dictionary<string, object?> { ["MT-Fault-StackTrace"] = "…", ["keep"] = 1 },
        };

        var outgoing = MessageEdit.ToOutgoing(row, new TransferOptions { DropMassTransitFaultHeaders = true });

        Assert.Equal("replies", outgoing.ReplyTo);
        Assert.Equal("rs", outgoing.ReplyToSessionId);
        Assert.Equal("orders", outgoing.To);
        Assert.Equal(TimeSpan.FromMinutes(30), outgoing.TimeToLive);
        Assert.Null(outgoing.ScheduledEnqueueTime);
        Assert.Equal(["keep"], outgoing.ApplicationProperties.Keys);

        var sdk = ServiceBusMessageService.ToSdkMessage(outgoing);
        Assert.Equal("replies", sdk.ReplyTo);
        Assert.Equal(TimeSpan.FromMinutes(30), sdk.TimeToLive);
        Assert.Equal(Encoding.UTF8.GetBytes("{}"), sdk.Body.ToArray());
    }

    [Fact]
    public void The_status_line_says_what_arrived_and_why_the_rest_did_not()
    {
        Assert.Equal("Resubmitted 3 messages.", MessagesViewModel.DescribeTransfer("Resubmitted", new TransferResult(3, []), 3, "gone"));

        var mixed = new TransferResult(2,
        [
            new TransferFailure(3, TransferProblem.NotFound, "gone"),
            new TransferFailure(4, TransferProblem.SendFailed, "Message too large."),
            new TransferFailure(5, TransferProblem.CopiedNotRemoved, "Lock lost"),
        ]);
        Assert.Equal(
            "Moved 2 of 5. 1 was gone. 1 failed: Message too large. 1 was copied but couldn't be removed, so it's in both places.",
            MessagesViewModel.DescribeTransfer("Moved", mixed, 5, "gone"));

        var stopped = new TransferResult(0, [new TransferFailure(1, TransferProblem.SendFailed, "Unauthorized")], "Unauthorized");
        Assert.Equal("Moved 0 of 1. 1 failed: Unauthorized. Nothing more was tried.", MessagesViewModel.DescribeTransfer("Moved", stopped, 1, "gone"));

        Assert.Equal("Moved 1 of 4. Stopped part-way.", MessagesViewModel.DescribeTransfer("Moved", new TransferResult(1, []) { Cancelled = true }, 4, "gone"));
    }

    private sealed class SyncProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}
