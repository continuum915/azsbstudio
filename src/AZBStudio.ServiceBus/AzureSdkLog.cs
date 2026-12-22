using System.Diagnostics.Tracing;
using AZBStudio.Core.Diagnostics;
using Azure.Core.Diagnostics;

namespace AZBStudio.ServiceBus;

/// <summary>
/// Copies the Azure SDK's own warnings and errors (retries, dropped links, throttling, sign-in failures) into the app's
/// log. The SDK writes no message bodies at this level. HTTP requests are logged by <see cref="ManagementRequestPolicy"/>.
/// </summary>
public static class AzureSdkLog
{
    /// <summary>Starts copying. Keep the result for as long as it should run.</summary>
    public static IDisposable Start() => new AzureEventSourceListener(
        (e, text) =>
        {
            if (e.EventSource.Name is "Azure-Messaging-ServiceBus" or "Azure-Identity")
            {
                AppLog.Write(e.Level <= EventLevel.Error ? LogLevel.Error : LogLevel.Warning, $"{e.EventSource.Name} {e.EventName}: {text}");
            }
        },
        EventLevel.Warning);
}
