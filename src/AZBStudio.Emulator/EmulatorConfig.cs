using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AZBStudio.Emulator;

// Shape of the emulator's Config.json. Entity "Properties" blocks are kept as raw JSON so
// a load-then-save round trip never drops settings this model doesn't know about.

public sealed class EmulatorConfig
{
    public UserConfig UserConfig { get; set; } = new();
}

public sealed class UserConfig
{
    public List<NamespaceConfig> Namespaces { get; set; } = [];

    public JsonObject? Logging { get; set; }

    [JsonExtensionData]
    public JsonObject? Extra { get; set; }
}

public sealed class NamespaceConfig
{
    public string Name { get; set; } = "sbemulatorns";

    public List<QueueConfig> Queues { get; set; } = [];

    public List<TopicConfig> Topics { get; set; } = [];
}

public sealed class QueueConfig
{
    public required string Name { get; set; }

    public JsonObject? Properties { get; set; }
}

public sealed class TopicConfig
{
    public required string Name { get; set; }

    public JsonObject? Properties { get; set; }

    public List<SubscriptionConfig> Subscriptions { get; set; } = [];
}

public sealed class SubscriptionConfig
{
    public required string Name { get; set; }

    public JsonObject? Properties { get; set; }

    public List<RuleConfig> Rules { get; set; } = [];
}

public sealed class RuleConfig
{
    public required string Name { get; set; }

    public JsonObject? Properties { get; set; }
}
