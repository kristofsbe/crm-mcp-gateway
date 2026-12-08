using System.ClientModel;
using Microsoft.Extensions.AI;

namespace Evals;

/// <summary>
/// Spaces model calls at least <paramref name="interval"/> apart and retries rate-limit (429) and
/// overload (503) answers with backoff, so a free-tier key stays within its per-minute quota.
/// </summary>
public sealed class ThrottledChatClient(IChatClient inner, TimeSpan interval) : DelegatingChatClient(inner)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DateTimeOffset _next = DateTimeOffset.MinValue;

    private static int Status(Exception e) => e switch
    {
        ClientResultException c => c.Status,
        Google.GenAI.ApiException g => g.StatusCode,
        _ => 0,
    };

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
    {
        var backoff = TimeSpan.FromSeconds(15);
        for (var attempt = 1; ; attempt++)
        {
            await Gate.WaitAsync(ct);
            try
            {
                var wait = _next - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                _next = DateTimeOffset.UtcNow + interval;
            }
            finally { Gate.Release(); }

            try
            {
                return await base.GetResponseAsync(messages, options, ct);
            }
            catch (Exception e) when (Status(e) is 429 or 503 or 500 && attempt < 8)
            {
                Console.WriteLine($"  ({Status(e)}, retrying in {backoff.TotalSeconds:0} s)");
                await Task.Delay(backoff, ct);
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 120));
            }
        }
    }
}
