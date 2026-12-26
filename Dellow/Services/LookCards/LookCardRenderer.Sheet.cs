using TerraFX.Interop.DirectX;

namespace Dellow.Services.LookCards;

/// <summary> The part that draws several looks on one picture. </summary>
internal sealed unsafe partial class LookCardRenderer
{
    private const float SheetGap = 28f;
    private const float SheetNameHeight = 44f;
    private const float SheetTitleHeight = 84f;
    private const float SheetFooterHeight = 52f;
    private const float PhotoShape = 0.75f;
    private const float LargestSheetPhoto = 480f;
    // Larger pictures are often refused by chats.
    private const float LargestSheetWidth = 2600f;

    public static LookCardPicture Draw(LookSheet sheet)
    {
        using var renderer = new LookCardRenderer(new LookCard(sheet.Title, string.Empty, null, [], []) { Style = sheet.Style });
        return renderer.DrawSheet(sheet);
    }

    private LookCardPicture DrawSheet(LookSheet sheet)
    {
        var hasNames = sheet.Photos.Any(photo => photo.Name.Length > 0);
        var nameHeight = hasNames ? SheetNameHeight : 0f;
        var columns = LookSheet.GetColumns(sheet.Photos.Count, PhotoShape);
        var rows = (sheet.Photos.Count + columns - 1) / columns;
        var photo = new Vector2(MathF.Floor(MathF.Min(LargestSheetPhoto, (LargestSheetWidth - Margin * 2f + SheetGap) / columns - SheetGap)), 0f);
        photo.Y = MathF.Round(photo.X / PhotoShape);
        var place = photo + new Vector2(SheetGap, SheetGap + nameHeight);
        var width = Margin * 2f + place.X * columns - SheetGap;
        var top = Margin + (sheet.Title.Length > 0 ? SheetTitleHeight : 0f);
        var height = top + place.Y * rows - SheetGap + SheetFooterHeight + Margin / 2f;
        return Render((int)width, (int)height, () =>
        {
            if (sheet.Title.Length > 0)
                DrawText(sheet.Title, TitleSize, Text, new Vector2(Margin, Margin - 10f), width - Margin * 2f, true);
            foreach (var (index, item) in sheet.Photos.Index())
            {
                // The last row is in the middle if it is not full.
                var row = index / columns;
                var inRow = Math.Min(columns, sheet.Photos.Count - row * columns);
                var position = new Vector2(Margin + (columns - inRow) * place.X / 2f + index % columns * place.X, top + row * place.Y);
                DrawSheetPhoto(item, position, photo);
                if (item.Name.Length > 0)
                    DrawText(item.Name, 25f, Text, position + new Vector2(0f, photo.Y + 6f), photo.X,
                        alignment: DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_CENTER);
            }

            DrawText("Made with Dellow", 20f, MutedText, new Vector2(Margin, height - Margin), width - Margin * 2f,
                alignment: DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_TRAILING);
        });
    }

    private void DrawSheetPhoto(LookSheetPhoto item, Vector2 position, Vector2 size)
    {
        using var photo = OpenPhoto(item.PhotoFile);
        uint width = 0, height = 0;
        if (photo.Get() != null)
            ThrowIfFailed(photo.Get()->GetSize(&width, &height));
        if (width > 0 && height > 0)
            DrawPhoto(photo.Get(), new Vector2(width, height), position, size);
        else
            FillRectangle(position, size, Line);
    }
}
