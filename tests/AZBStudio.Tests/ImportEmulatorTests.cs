using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.ServiceBus;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

/// <summary>Exporting from one queue and importing into another on a running emulator. Skipped unless AZBSTUDIO_EMULATOR=1.</summary>
[Collection("emulator")]
public sealed class ImportEmulatorTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Exported_messages_arrive_unchanged_in_another_queue()
    {
        if (Environment.GetEnvironmentVariable("AZBSTUDIO_EMULATOR") != "1")
        {
            Assert.Skip("Set AZBSTUDIO_EMULATOR=1 with the emulator running to run this test.");
        }

        var profile = new EmulatorProfile { Name = "Local emulator" };
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(profile.SecretKey, DefaultProfiles.EmulatorDefaultSasKey, Ct);
        await using var connection = await new ServiceBusConnectionService(new ServiceBusClientFactory(secrets)).ConnectAsync(profile, Ct);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var from = EntityPath.Queue("import-from-" + suffix);
        var to = EntityPath.Queue("import-to-" + suffix);
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.Path);
        await connection.Entities.CreateAsync(EntityDescriptor.From(from, new QueueSettings()), Ct);
        try
        {
            await connection.Entities.CreateAsync(EntityDescriptor.From(to, new QueueSettings()), Ct);
            await connection.Messages.SendAsync(from, [.. Enumerable.Range(1, 120).Select(i => new OutgoingMessage(Encoding.UTF8.GetBytes($"{{ \"n\": {i} }}"))
            {
                MessageId = $"m{i}",
                ReplyTo = "answers",
                To = "there",
                TimeToLive = TimeSpan.FromMinutes(30),
                ApplicationProperties = new Dictionary<string, object?> { ["n"] = (long)i, ["id"] = Guid.NewGuid() },
            })], Ct);
            var original = await PeekAsync(connection.Messages, from, 120);
            await File.WriteAllTextAsync(dir.File("a.json"), MessageExport.ToJson(from, SubQueue.None, original, null, DateTimeOffset.UtcNow), Ct);

            var file = await MessageImport.ReadAsync(dir.File("a.json"), Ct);
            var result = await connection.Messages.CopyAsync(to, file.Messages, TransferOptions.Default, null, Ct);

            Assert.True(result.Succeeded);
            var arrived = (await PeekAsync(connection.Messages, to, 120)).ToDictionary(m => m.MessageId!);
            foreach (var m in original)
            {
                var copy = arrived[m.MessageId!];
                Assert.Equal(m.Body.ToArray(), copy.Body.ToArray());
                Assert.Equal((m.ReplyTo, m.To, m.TimeToLive), (copy.ReplyTo, copy.To, copy.TimeToLive));
                Assert.Equal(m.ApplicationProperties.OrderBy(p => p.Key), copy.ApplicationProperties.OrderBy(p => p.Key));
            }
        }
        finally
        {
            await connection.Entities.DeleteAsync(from, Ct);
            if (await connection.Entities.GetAsync(to, Ct) is not null)
            {
                await connection.Entities.DeleteAsync(to, Ct);
            }
        }
    }

    private static async Task<List<ServiceBusMessageView>> PeekAsync(IMessageService messages, EntityPath path, int count)
    {
        var all = new List<ServiceBusMessageView>();
        for (var tries = 0; all.Count < count && tries < 40; tries++)
        {
            var page = await messages.PeekAsync(path, SubQueue.None, all.Count == 0 ? null : all[^1].SequenceNumber + 1, 250, Ct);
            all.AddRange(page);
            if (page.Count == 0)
            {
                await Task.Delay(500, Ct);
            }
        }

        Assert.Equal(count, all.Count);
        return all;
    }
}
