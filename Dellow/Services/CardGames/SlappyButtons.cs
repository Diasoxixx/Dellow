namespace Dellow.Services.CardGames;

/// <summary> What the plugin Slappy and Grabby shows the user to press, while it is their turn. </summary>
/// <param name="Min"> The upper left corner of everything that belongs to it, on the screen. </param>
/// <param name="RaiseTo"> The bet that is chosen with the slider in poker. </param>
public readonly record struct SlappyControls(Vector2 Min, Vector2 Max, long RaiseTo);

/// <summary> Something to press on the screen, and what to say about it. </summary>
/// <param name="LabelTop"> Below this height there are no buttons any more. </param>
public readonly record struct SlappyMark(Vector2 Center, Vector2 Size, string Text, float LabelTop);

/// <summary>
/// Knows where the buttons for a move are. The plugin only tells where all of them together are,
/// but they always lie in the same places in there.
/// </summary>
public static class SlappyButtons
{
    /// <summary> The size of everything in poker, before it is made larger for the screen. </summary>
    private static readonly Vector2 PokerSize = new(508, 102);
    private const float BlackjackHeight = 98;
    private const float BlackjackWidth = 272;
    private const float WidthPerCard = 30;
    /// <summary> With the button to surrender, all others are further left. </summary>
    private const float SurrenderWidth = 42;
    private static readonly Vector2 InsuranceSize = new(304, 98);
    /// <summary> How far the sizes may be off, as a part of them. With more, this version looks different. </summary>
    private const float Tolerance = 0.01f;

    /// <returns> Null if the plugin has its buttons in other places now. </returns>
    public static SlappyMark? FindBlackjack(SlappyControls controls, int cardCount, BlackjackMove move)
    {
        var width = BlackjackWidth + WidthPerCard * cardCount;
        var further = 0f;
        if (GetScale(controls, new Vector2(width, BlackjackHeight)) is not { } scale)
        {
            if (GetScale(controls, new Vector2(width + SurrenderWidth, BlackjackHeight)) is not { } wider)
                return null;
            (scale, further) = (wider, SurrenderWidth);
        }

        // Counted from the lower right corner.
        var (center, size) = move switch
        {
            BlackjackMove.Hit => (new Vector2(-178, -54), new Vector2(72, 34)),
            BlackjackMove.Stand => (new Vector2(-98, -54), new Vector2(80, 34)),
            BlackjackMove.Double => (new Vector2(-148, -19), new Vector2(132, 27)),
            BlackjackMove.Surrender => (new Vector2(-8, -54), new Vector2(88, 27)),
            _ => (new Vector2(-42, -19), new Vector2(70, 27))
        };
        return new SlappyMark(controls.Max + (center - new Vector2(further, 0)) * scale, size * scale, "Press this", controls.Max.Y);
    }

    /// <returns> Null if the plugin has its buttons in other places now. </returns>
    public static SlappyMark? FindInsurance(SlappyControls controls, bool takesIt)
        => GetScale(controls, InsuranceSize) is not { } scale ? null
            : takesIt ? new SlappyMark(controls.Max + new Vector2(-210, -26) * scale, new Vector2(160, 34) * scale, "Press this", controls.Max.Y)
            : new SlappyMark(controls.Max + new Vector2(-68, -26) * scale, new Vector2(108, 34) * scale, "Press this", controls.Max.Y);

    /// <summary> A raise can take two steps: the bet is chosen first, and then the button is pressed. </summary>
    /// <returns> Null if the plugin has its buttons in other places now. </returns>
    public static SlappyMark? FindPoker(SlappyControls controls, PokerSpot spot, PokerOption option)
    {
        if (GetScale(controls, PokerSize) is not { } scale)
            return null;

        var (center, size, text) = option.Move switch
        {
            PokerMove.Fold => (new Vector2(-304, -54), new Vector2(80, 34), "Press this"),
            PokerMove.Check or PokerMove.Call => (new Vector2(-198, -54), new Vector2(122, 34), "Press this"),
            _ when IsChosen(spot, option, controls.RaiseTo) => (new Vector2(-74, -54), new Vector2(120, 34), "Press this"),
            _ => option.Size switch
            {
                PokerRaiseSize.HalfPot => (new Vector2(-322, -23), new Vector2(48, 22), "First press this"),
                PokerRaiseSize.Pot => (new Vector2(-278, -23), new Vector2(36, 22), "First press this"),
                PokerRaiseSize.ThirdPot or PokerRaiseSize.TwicePot => (new Vector2(-128, -23), new Vector2(240, 22), $"First pull this to {CardWords.Short(option.To)}"),
                PokerRaiseSize.AllIn => (new Vector2(-128, -23), new Vector2(240, 22), "First pull this all the way to the right"),
                _ => (new Vector2(-128, -23), new Vector2(240, 22), "First pull this all the way to the left")
            }
        };
        return new SlappyMark(controls.Max + center * scale, size * scale, text, controls.Max.Y);
    }

    /// <summary> The plugin rounds the bets a bit. </summary>
    public static bool IsChosen(PokerSpot spot, PokerOption option, long raiseTo)
        => option.Size switch
        {
            PokerRaiseSize.AllIn => raiseTo >= spot.MostRaise,
            PokerRaiseSize.Least => raiseTo <= option.To + spot.Step,
            _ => raiseTo < spot.MostRaise && Math.Abs(raiseTo - option.To) <= Math.Max(spot.Step, option.To / 16)
        };

    private static float? GetScale(SlappyControls controls, Vector2 size)
    {
        var real = controls.Max - controls.Min;
        var scale = real.X / size.X;
        return scale > 0 && float.IsFinite(scale) && Math.Abs(real.Y - size.Y * scale) <= Tolerance * real.Y + 1 ? scale : null;
    }
}
