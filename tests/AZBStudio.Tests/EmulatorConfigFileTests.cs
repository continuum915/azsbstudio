using System.Text.Json.Nodes;
using AZBStudio.Emulator;

namespace AZBStudio.Tests;

public class EmulatorConfigFileTests
{
    private const string SampleConfig = """
        {
          "UserConfig": {
            "Namespaces": [
              {
                "Name": "sbemulatorns",
                "Queues": [
                  { "Name": "queue.1", "Properties": { "MaxDeliveryCount": 3, "RequiresSession": false } }
                ],
                "Topics": [
                  {
                    "Name": "topic.1",
                    "Properties": { "DefaultMessageTimeToLive": "PT1H" },
                    "Subscriptions": [
                      {
                        "Name": "subscription.1",
                        "Properties": { "MaxDeliveryCount": 3 },
                        "Rules": [
                          { "Name": "app-prop-filter-1", "Properties": { "FilterType": "Correlation", "CorrelationFilter": { "ContentType": "application/text" } } }
                        ]
                      }
                    ]
                  }
                ]
              }
            ],
            "Logging": { "Type": "File" }
          }
        }
        """;

    [Fact]
    public void Parses_namespaces_queues_topics_subscriptions_and_rules()
    {
        var config = EmulatorConfigFile.Deserialize(SampleConfig);

        var ns = Assert.Single(config.UserConfig.Namespaces);
        Assert.Equal("queue.1", Assert.Single(ns.Queues).Name);
        var sub = Assert.Single(Assert.Single(ns.Topics).Subscriptions);
        Assert.Equal("app-prop-filter-1", Assert.Single(sub.Rules).Name);
    }

    [Fact]
    public void Round_trip_keeps_unknown_properties()
    {
        var config = EmulatorConfigFile.Deserialize(SampleConfig);

        var roundTripped = JsonNode.Parse(EmulatorConfigFile.Serialize(config));

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(SampleConfig), roundTripped));
    }
}
