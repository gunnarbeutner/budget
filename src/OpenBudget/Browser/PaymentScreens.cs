using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace OpenBudget.Browser;

/// <summary>
/// A payment's browser that its owner may see and use on the shared screen (see <see cref="RemoteScreen"/>). Unlike a
/// sync's kept browser, a payment's can be shown after the sign-in, but only once the app has stopped using the page.
/// </summary>
public sealed class PaymentScreen
{
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal PaymentScreen(string ownerUserId, string screenId)
    {
        OwnerUserId = ownerUserId;
        ScreenId = screenId;
    }

    /// <summary>Unguessable, like a web login's id. The owner is checked as well.</summary>
    public string Id { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public string OwnerUserId { get; }

    public string ScreenId { get; }

    /// <summary>Completes when the browser may no longer be shown.</summary>
    public Task Ended => _ended.Task;

    internal void End() => _ended.TrySetResult();
}

/// <summary>The payment browsers that may be shown at the moment.</summary>
public sealed class PaymentScreens
{
    private readonly ConcurrentDictionary<string, PaymentScreen> _open = new(StringComparer.Ordinal);
    private readonly RemoteScreen? _screen;

    public PaymentScreens(RemoteScreen? screen) => _screen = screen;

    /// <summary>The payment browser with this id, only if it may be shown to <paramref name="userId"/>.</summary>
    public PaymentScreen? Find(string id, string userId) =>
        _open.TryGetValue(id, out var s) && string.Equals(s.OwnerUserId, userId, StringComparison.Ordinal) ? s : null;

    internal PaymentScreen Open(string ownerUserId, string screenId)
    {
        var screen = new PaymentScreen(ownerUserId, screenId);
        _open[screen.Id] = screen;
        return screen;
    }

    /// <summary>Ends the owner's control: once this returns, the stream is cut and its token was revoked.</summary>
    internal async Task CloseAsync(PaymentScreen screen)
    {
        _open.TryRemove(screen.Id, out _);
        screen.End();
        if (_screen != null) await _screen.EndSessionAsync(screen.Id);
    }
}
