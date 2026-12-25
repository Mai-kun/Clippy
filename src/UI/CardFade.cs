namespace Clippy;

/// <summary>
/// How opaque the notification card is at a given moment. Both platforms' cards ask this on every tick.
///
/// The opacity follows from the clock alone. There used to be a phase machine per platform, moved on by
/// the ticks, and a card that got a new text in the middle of a fade could stay in the wrong phase:
/// parked on the screen for minutes, or half transparent until the next card.
/// </summary>
internal sealed class CardFade
{
    public const int FadeInMs = 120;
    public const int FadeOutMs = 220;

    /// <summary>
    /// A sticky card waits for the next step of its operation, but not longer than this: a download that
    /// hangs must not hold the screen hostage.
    /// </summary>
    public const int StickyMs = 30_000;

    private long start;
    private int holdMs;
    private bool shown;

    /// <summary>
    /// A new card, or a new text on the card that is up. The fade-in goes on from the opacity the card
    /// has at this moment, so replacing a text neither blinks nor jumps.
    /// </summary>
    public void Show(NotificationPayload payload, long now)
    {
        start = now - Alpha(now) * FadeInMs / 255;
        holdMs = payload.Sticky ? StickyMs : payload.HoldMs;
        shown = true;
    }

    /// <summary>0 to 255.</summary>
    public int Alpha(long now)
    {
        if (IsOver(now))
            return 0;

        var elapsed = now - start;
        if (elapsed < FadeInMs)
            return (int)(elapsed * 255 / FadeInMs);

        var remaining = FadeInMs + holdMs + FadeOutMs - elapsed;
        return remaining >= FadeOutMs ? 255 : (int)(remaining * 255 / FadeOutMs);
    }

    /// <summary>True when there is nothing on the screen any more, and before the first card.</summary>
    public bool IsOver(long now) => !shown || now - start >= FadeInMs + holdMs + FadeOutMs;
}
