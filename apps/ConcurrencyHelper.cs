using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace apps;

public static class ConcurrencyHelper
{
    public delegate Task OnPublicationDelegate<in T, TMessage>(T item, ChannelWriter<TMessage> writer, CancellationToken cancellationToken);

    public static async IAsyncEnumerable<TMessage> WhenAll<T, TMessage>(this IEnumerable<T> tasks,
        OnPublicationDelegate<T, TMessage> onPublication,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<TMessage>(new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

        var producerTask = Task.WhenAll(tasks.Select(task => onPublication(task, channel.Writer, cancellationToken)))
            .ContinueWith(t =>
            {
                // Observe the faulted task to prevent UnobservedTaskException in GC.
                _ = t.Exception;
                channel.Writer.TryComplete();
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

        try
        {
            await foreach (var result in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return result;
            }
        }
        finally
        {
            // A cancelled reader stops at once. The producers have the same token, so they end soon too, and the
            // caller can then change the items without a late producer writing to them.
            if (cancellationToken.IsCancellationRequested)
            {
                await producerTask.ConfigureAwait(false);
            }
        }

        await producerTask.ConfigureAwait(false);
    }
}