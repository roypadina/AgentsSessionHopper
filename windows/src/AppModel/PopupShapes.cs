namespace SessionHopper.App;

public readonly record struct PopupSize(double Width, double Height);

/// <summary>A place on the screen, measured from its top left corner downwards.</summary>
public readonly record struct PopupRect(double X, double Y, double Width, double Height)
{
    public double Bottom => Y + Height;
    public double MiddleX => X + Width / 2;
}

/// <param name="Open">The card's full size.</param>
/// <param name="Collapsed">Its small size until pointed at or clicked. Null: always open.</param>
/// <param name="Inset">Clear margin at the sides and the bottom, for a shape that draws its own shadow or changes size.</param>
public sealed record PopupGeometry(PopupSize Open, PopupSize? Collapsed = null, double Inset = 0)
{
    /// <summary>The window: the open card plus its margin. The top edge stays where it is.</summary>
    public PopupSize Window => new(Open.Width + 2 * Inset, Open.Height + Inset);
}

/// <summary>The sizes of the four shapes and where they stand. The look is the app's.</summary>
public static class PopupLayout
{
    /// <summary>Between the top of the free screen and the pop-up.</summary>
    public const double Margin = 12;

    /// <summary>It fades in while it slides down by <see cref="Slide"/>; without motion it only fades, in <see cref="OpenStill"/>.</summary>
    public const double OpenSeconds = 0.28, OpenStill = 0.12, ResizeSeconds = 0.2, CloseSeconds = 0.15, Slide = 14;

    public static PopupGeometry Geometry(AlertStyle shape, PopupContent content)
    {
        switch (shape)
        {
            case AlertStyle.Hairline: return new(new(560, 184));
            case AlertStyle.Capsule: return new(new(680, 176), new(680, 56), 28);
            case AlertStyle.Island: return new(new(600, 172), new(600, 40), 28);  // wide enough for the app's name and the title
            default:
                var rows = ((content.Flow?.All.Count ?? 0) + 2) / 3;
                var middle = content.Flow is not null ? 68 : content.Meta is not null ? 18 : 0;
                var grid = rows > 0 ? 10 + rows * 33 + (rows - 1) * 6 : 0;
                return new(new(460, 96 + middle + grid + (content.Actions.Count == 0 ? 0 : 43)));
        }
    }

    /// <summary>Where a pop-up on its own stands: in the middle at the top; an Island hangs from the edge of the screen.</summary>
    public static PopupRect Place(AlertStyle shape, PopupContent content, PopupRect free)
    {
        var size = Geometry(shape, content).Window;
        return new(free.MiddleX - size.Width / 2, free.Y + (shape == AlertStyle.Island ? 0 : Margin), size.Width, size.Height);
    }
}

/// <param name="Urgent">It starts open.</param>
public sealed record PopupBlockRow(string Id, PopupContent Content, bool Urgent = false);

/// <summary>
/// Which rows of a group are open: a click opens one row and closes the one opened before. Urgent rows start open and close only on their own
/// click. With <see cref="Always"/> every row is open and none can be closed.
/// </summary>
internal sealed class PopupBlockState
{
    private string? expanded;
    private readonly HashSet<string> collapsed = new(StringComparer.Ordinal);

    internal bool Always { get; set; }
    internal bool IsOpen(PopupBlockRow row) => Always || (row.Urgent ? !collapsed.Contains(row.Id) : expanded == row.Id);

    internal void Toggle(PopupBlockRow row)
    {
        if (Always || row.Urgent)
        {
            if (!collapsed.Remove(row.Id)) collapsed.Add(row.Id);
        }
        else expanded = expanded == row.Id ? null : row.Id;
    }

    /// <summary>Rows that left the group forget their state.</summary>
    internal void Keep(IReadOnlySet<string> ids)
    {
        if (expanded is not null && !ids.Contains(expanded)) expanded = null;
        collapsed.IntersectWith(ids);
    }
}

/// <summary>
/// The sizes of a group: one card, its top edge fixed, only its height changes. Every part of a row has a fixed height, so the window is sized
/// from its content and never measured.
/// </summary>
public static class PopupBlockLayout
{
    public const double Width = 480, Header = 40, Row = 56, More = 44, Divider = 1;
    public const int MaxRows = 5;
    /// <summary>Under the last row's card.</summary>
    public const double Foot = 6;
    /// <summary>The parts of an open row under its first 56.</summary>
    public const double Detail = 34, Meta = 18, Flow = 68, Actions = 42, Bottom = 12;

    public static double RowHeight(PopupContent c, bool open) => !open ? Row
        : Row + Detail + (c.Meta is null ? 0 : Meta) + (c.Flow is null ? 0 : Flow) + (c.Actions.Count > 1 ? Actions : 0) + Bottom;

    /// <summary>
    /// How many rows show, the rest goes under "+N more": at most <see cref="MaxRows"/>, and only as many as fit <paramref name="room"/> with every one
    /// open, so that opening a row never pushes another out. The first always shows.
    /// </summary>
    public static int Shown(IReadOnlyList<PopupContent> rows, double room)
    {
        var count = Math.Min(rows.Count, MaxRows);
        while (count > 1 && Height([.. rows.Select(r => (r, true))], count) > room) count--;
        return count;
    }

    /// <summary>The card's height with the first <paramref name="shown"/> rows, and "+N more" when rows are left out.</summary>
    public static double Height(IReadOnlyList<(PopupContent Content, bool Open)> rows, int shown) =>
        Header + rows.Take(shown).Sum(r => Divider + RowHeight(r.Content, r.Open)) + (shown < rows.Count ? Divider + More : Foot);

    /// <summary>In the middle at the top of the free screen, <see cref="PopupLayout.Margin"/> under its edge whatever the height, never taller than fits.</summary>
    public static PopupRect Place(double height, PopupRect free) =>
        new(free.MiddleX - Width / 2, free.Y + PopupLayout.Margin, Width, Math.Min(height, free.Height - 2 * PopupLayout.Margin));
}
