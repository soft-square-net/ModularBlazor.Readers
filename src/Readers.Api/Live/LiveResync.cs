using Microsoft.AspNetCore.SignalR;
using StackExchange.Redis;

namespace soft.square.net.Readers.Api.Live;

/// <summary>
/// While a replica's backplane connection was down, or was still subscribing again, a message may have passed its
/// clients by. They stay connected and cannot know, so after the connection is back they are asked to read
/// <c>/v1/live/missed</c>. The signal carries nothing.
/// </summary>
internal sealed class LiveResync(IServiceProvider services, ILogger<LiveResync> log)
{
    public const string ClientMethod = "resync";

    /// <summary>Time for the channels to be subscribed again.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

    private int _pending;

    public void Watch(IConnectionMultiplexer backplane) => backplane.ConnectionRestored += (_, _) => _ = SignalAsync();

    private async Task SignalAsync()
    {
        // Several connections come back together: one signal.
        if (Interlocked.Exchange(ref _pending, 1) == 1) return;
        try
        {
            await Task.Delay(Settle);
            Interlocked.Exchange(ref _pending, 0);
            await services.GetRequiredService<IHubContext<ReadersHub>>().Clients.All.SendAsync(ClientMethod);
        }
        catch (Exception e)
        {
            Interlocked.Exchange(ref _pending, 0);
            log.LogWarning(e, "Asking readers to read what they missed failed");
        }
    }
}
