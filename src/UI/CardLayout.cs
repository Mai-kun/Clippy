namespace Clippy;

/// <summary>One line of text and the y of its baseline, in pixels from the card's top.</summary>
internal readonly record struct CardLine(string Text, int Baseline);

/// <summary>The progress bar's rectangle, in pixels from the card's top-left corner.</summary>
internal readonly record struct CardBar(int Left, int Top, int Right, int Bottom);

/// <summary>
/// Where everything on the notification card goes. The Windows and the Linux card both draw from this,
/// so a padding is changed once and the two cannot drift apart.
///
/// The card has one width and grows downwards: a message wraps, up to <see cref="MaxMessageLines"/>
/// lines. It used to widen instead, and the summary of an update made it a thousand pixels wide.
///
/// Paddings are measured to what the eye sees: the top of the capitals and the baseline. A font's own
/// box has empty space above the capitals and little below the baseline, and centring that box left the
/// text sitting low on the card.
/// </summary>
internal sealed record CardLayout(
    int Width, int Height, int CornerRadius, int Border, int TextX,
    CardLine Title, IReadOnlyList<CardLine> Message, CardBar? Bar)
{
    // Design units, i.e. pixels at 96 DPI. Compute() multiplies them by the monitor's scale.
    public const int DesignWidth = 320;
    /// <summary>Between the card and the edges of the screen.</summary>
    public const int DesignMargin = 16;
    public const int TitleFontPx = 14;
    public const int MessageFontPx = 12;
    public const int MaxMessageLines = 3;

    private const int SidePadding = 16;
    private const int TextPadding = 18;
    private const int TitleCapHeight = 10;
    private const int TitleToMessage = 18;
    private const int MessageLineStep = 16;
    private const int BaselineToBar = 14;
    private const int BarHeight = 6;
    // The bar is a solid shape, so its gap to the bottom edge equals the one to the sides.
    private const int BarBottomPadding = SidePadding;

    /// <summary>The two measuring functions return a text's width in pixels in the already scaled fonts.</summary>
    public static CardLayout Compute(
        NotificationPayload payload, float scale, Func<string, int> titleWidth, Func<string, int> messageWidth)
    {
        int Px(int design) => (int)MathF.Round(design * scale);

        var textX = Px(SidePadding);
        var width = Px(DesignWidth);
        var textWidth = width - 2 * textX;

        var y = TextPadding + TitleCapHeight;
        var title = new CardLine(Wrap(payload.Title, textWidth, 1, titleWidth).FirstOrDefault(""), Px(y));

        var message = new List<CardLine>();
        foreach (var line in Wrap(payload.Subtitle, textWidth, MaxMessageLines, messageWidth))
        {
            y += message.Count == 0 ? TitleToMessage : MessageLineStep;
            message.Add(new CardLine(line, Px(y)));
        }

        CardBar? bar = null;
        if (payload.Progress is not null || payload.Indeterminate)
        {
            y += BaselineToBar;
            bar = new CardBar(textX, Px(y), width - textX, Px(y) + Px(BarHeight));
            y += BarHeight + BarBottomPadding;
        }
        else
        {
            y += TextPadding;
        }

        return new CardLayout(width, Px(y), Px(12), Math.Max(1, Px(1)), textX, title, message, bar);
    }

    /// <summary>
    /// Breaks a text at spaces into lines that fit. What is left over after the last line, and a single
    /// word wider than the card, end in an ellipsis or in the middle of the word: nothing runs past the
    /// padding.
    /// </summary>
    internal static List<string> Wrap(string text, int maxWidth, int maxLines, Func<string, int> width)
    {
        var lines = new List<string>();
        // An exception's message can carry line breaks, and neither card can draw one.
        var rest = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        while (rest.Length > 0)
        {
            if (width(rest) <= maxWidth)
            {
                lines.Add(rest);
                break;
            }

            if (lines.Count == maxLines - 1)
            {
                lines.Add(rest[..LongestFit(rest, "\u2026", maxWidth, width)].TrimEnd() + "\u2026");
                break;
            }

            var cut = LongestFit(rest, "", maxWidth, width);
            var space = rest.LastIndexOf(' ', Math.Min(cut, rest.Length - 1));
            if (space > 0)
                cut = space;
            lines.Add(rest[..cut]);
            rest = rest[cut..].TrimStart();
        }
        return lines;
    }

    /// <summary>How many characters of the text fit together with the suffix; at least one.</summary>
    private static int LongestFit(string text, string suffix, int maxWidth, Func<string, int> width)
    {
        var fits = 1;
        var tooLong = text.Length;
        while (tooLong - fits > 1)
        {
            var middle = (fits + tooLong) / 2;
            if (width(text[..middle] + suffix) <= maxWidth)
                fits = middle;
            else
                tooLong = middle;
        }

        // Never between the two halves of an emoji.
        if (fits < text.Length && char.IsLowSurrogate(text[fits]))
            fits += fits > 1 ? -1 : 1;
        return fits;
    }
}
