using System.Numerics;

namespace WardrobeBridge.Ui;

/// <summary>
/// Pure hit geometry for the conversation list's hover close (✕) button.
///
/// The bug this replaces: the close <c>InvisibleButton</c> was only SUBMITTED in a frame where
/// the ROW item reported <c>IsItemHovered()</c>. Dear ImGui resolves overlapping items inside a
/// window by giving hover to the LAST submitted item when the mouse moves between them
/// (<c>ItemHoverable</c>'s "first-id-wins while active, else last" rule). The close button sits
/// INSIDE the row rect and is submitted after the row, so as soon as the pointer came over the
/// ✕ the close item took hover: the NEXT frame the row's <c>IsItemHovered()</c> was false, the
/// close item was not submitted at all, the row became hovered again, and the ✕ flickered —
/// the click landed on a frame where the button wasn't there (or on the row image, which opened
/// the chat instead of closing it).
///
/// The rule: the row's hover state OWNS the close zone (not a widget's), the close button is
/// submitted whenever the pointer is inside the row (letting ImGui track press/hold on the
/// button itself across frames), and a click inside the close zone never reaches the row's own
/// open-chat handler. Geometry is a pure function so the layout and the routing can be tested
/// without a game assembly.
/// </summary>
public static class ConversationRowHit
{
    /// <summary>The ✕ button's screen rect inside a row that starts at <paramref name="rowMin"/>:
    /// a square of side <c>16*scale</c> inset <c>8*scale</c> from the row's right edge, vertically
    /// centred. <paramref name="rowW"/> and <paramref name="rowH"/> are the row's own size.</summary>
    public static (Vector2 Min, Vector2 Max) CloseRect(Vector2 rowMin, float rowW, float rowH, float scale)
    {
        var d = 16f * scale;
        var min = new Vector2(rowMin.X + rowW - d - 8f * scale, rowMin.Y + (rowH - d) * 0.5f);
        return (min, min + new Vector2(d, d));
    }

    /// <summary>True when the pointer is inside the row rect (the row owns "show the ✕"): the
    /// close item is submitted whenever this holds, so the button exists on the frame the pointer
    /// is already over it and a press/release pair can never span an unsubmitted frame.</summary>
    public static bool PointerInRow(Vector2 pointer, Vector2 rowMin, Vector2 rowMax)
        => pointer.X >= rowMin.X && pointer.X <= rowMax.X && pointer.Y >= rowMin.Y && pointer.Y <= rowMax.Y;

    /// <summary>True when the pointer is inside the close zone. The row's own click handler must
    /// yield to the close button here: with the close item submitted after the row, ImGui's
    /// overlapping-item rule can give the row the click on the frame the pointer enters the
    /// zone, which would open the chat the user asked to close.</summary>
    public static bool PointerInClose(Vector2 pointer, Vector2 closeMin, Vector2 closeMax)
        => pointer.X >= closeMin.X && pointer.X <= closeMax.X && pointer.Y >= closeMin.Y && pointer.Y <= closeMax.Y;
}
