using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Templates;
using AZBStudio.Core.ViewModels;
using AZBStudio.ServiceBus;

namespace AZBStudio.Tests;

/// <summary>Sending one message many times to a running emulator. Skipped unless AZBSTUDIO_EMULATOR=1.</summary>
[Collection("emulator")]
public sealed class BulkSendEmulatorTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_message_arrives_once_with_its_number()
    {
        if (Environment.GetEnvironmentVariable("AZBSTUDIO_EMULATOR") != "1")
        {
            Assert.Skip("Set AZBSTUDIO_EMULATOR=1 with the emulator running to run this test.");
        }

        var profile = new EmulatorProfile { Name = "Local emulator" };
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(profile.SecretKey, DefaultProfiles.EmulatorDefaultSasKey, Ct);
        await using var connection = await new ServiceBusConnectionService(new ServiceBusClientFactory(secrets)).ConnectAsync(profile, Ct);
        var queue = EntityPath.Queue("bulk-" + Guid.NewGuid().ToString("N")[..8]);
        await connection.Entities.CreateAsync(EntityDescriptor.From(queue, new QueueSettings { RequiresDuplicateDetection = true }), Ct);
        try
        {
            var bulk = new BulkSendViewModel(null);
            var composer = new MessageComposer { Target = queue, Profile = profile, Body = "{{$number}}" };
            Assert.True(await bulk.StartAsync(new BulkSendRequest(connection.Messages, composer, 1, 350, null)));
            Assert.Equal(350, (await bulk.Run)?.Sent);
            Assert.True(await bulk.StartAsync(new BulkSendRequest(connection.Messages, composer, 351, 370, 10)));
            var paced = await bulk.Run;
            Assert.Equal(20, paced?.Sent);
            Assert.InRange(paced!.Elapsed.TotalSeconds, 1.8, 6);

            var numbers = new List<int>();
            long? from = null;
            while (await connection.Messages.PeekAsync(queue, SubQueue.None, from, 100, Ct) is { Count: > 0 } page)
            {
                numbers.AddRange(page.Select(m => int.Parse(Encoding.UTF8.GetString(m.Body.Span), System.Globalization.CultureInfo.InvariantCulture)));
                from = page[^1].SequenceNumber + 1;
            }

            Assert.Equal(Enumerable.Range(1, 370), numbers.Order());
        }
        finally
        {
            await connection.Entities.DeleteAsync(queue, Ct);
        }
    }
}
