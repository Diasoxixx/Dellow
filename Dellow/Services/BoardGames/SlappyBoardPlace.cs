using System.Reflection;
using static Dellow.Services.BoardGames.SlappyBoardReader;

namespace Dellow.Services.BoardGames;

/// <summary> Where the board of the plugin Slappy and Grabby is. </summary>
/// <param name="IsFlat"> Whether it is the board on the screen, in pixels. Otherwise it stands in the world. </param>
/// <param name="Origin"> The outer corner of the square a1. </param>
/// <param name="File"> The way from there to b1, as long as a square. </param>
/// <param name="Row"> The way from there to a2, as long as a square. </param>
public readonly record struct SlappyBoardPlace(bool IsFlat, Vector3 Origin, Vector3 File, Vector3 Row)
{
    /// <summary> The window in which the plugin draws the board on the screen, and everything over the one on the table. </summary>
    public const string WindowName = "##slappyboard";

    private const BindingFlags AllMembers = Members | BindingFlags.Static;
    private const string Namespace = "GrabbySlappy";
    // The size of a square and of the edge around the flat board, before it is scaled.
    private const float FlatSquare = 35f;
    private const float FlatEdge = 19f;
    private const float FlatMargin = 28f;

    /// <summary> Where something is, counted in squares from the corner of a1. </summary>
    public Vector3 At(Vector2 point)
        => Origin + File * point.X + Row * point.Y;

    /// <summary> Has to be called while windows are drawn, because the plugin changes its boards then. </summary>
    /// <returns> The board on the screen, the one on the table if that one is put away, or null without any. </returns>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static SlappyBoardPlace? Find(object plugin, SlappyBoard board)
    {
        var boards = Get<object>(Get<object>(plugin, "games"), "Boards");
        var settings = Get<object>(boards, "config");
        return Get<bool>(settings, "RpBoardFlat") ? FindFlat(boards, settings, board.OwnSide) : FindOnTable(boards);
    }

    private static SlappyBoardPlace FindFlat(object boards, object settings, int ownSide)
    {
        var assembly = boards.GetType().Assembly;
        var scale = GetStatic<float>(assembly, "WindowScale", "UiScale") * GetStatic<float>(assembly, "BubbleArt", "BubbleUsual");
        var room = GetStatic<object>(assembly, "GameRoom", "Now");
        var (start, area) = (Get<Vector2>(room, "Pos"), Get<Vector2>(room, "Size"));
        var whole = new Vector2(8 * FlatSquare + 2 * FlatEdge) * scale;
        // The user can move it and make it larger.
        var view = PartOf(boards, "Hud");
        var place = GetStatic<object>(view.GetType(), "boardView");
        var (corner, zoom) = Call<(Vector2, float)>(place, "Place", SlappyBoardReader.Find(settings, "RpGameViews"), start, area, whole,
            new Vector2(area.X - whole.X - FlatMargin * scale, (area.Y - whole.Y) / 2));
        var square = FlatSquare * scale * zoom;
        corner += new Vector2(FlatEdge * scale * zoom);
        // The own pieces are at the bottom.
        return ownSide > 0
            ? new SlappyBoardPlace(true, new Vector3(corner.X, corner.Y + 8 * square, 0), new Vector3(square, 0, 0), new Vector3(0, -square, 0))
            : new SlappyBoardPlace(true, new Vector3(corner.X + 8 * square, corner.Y, 0), new Vector3(-square, 0, 0), new Vector3(0, square, 0));
    }

    private static SlappyBoardPlace? FindOnTable(object boards)
    {
        var key = Get<string>(boards, "boardMine");
        if (key.Length == 0 || FindTable(boards, key) is not { } table || Call<object?>(boards, "BoardItem", key) is not { } item)
            return null;

        var thing = Get<object>(item, "P");
        var frame = Call<object>(boards, "BoardFrameOf", thing);
        var size = Call<float>(boards, "BoardSize", thing);
        var scene = Get<object>(table, "Scene");
        var first = CenterOf(0);
        var file = (CenterOf(7) - first) / 7;
        var row = (CenterOf(56) - first) / 7;
        return new SlappyBoardPlace(false, first - (file + row) / 2, file, row);

        Vector3 CenterOf(int square)
            => Call<Vector3>(frame, "World", Call<Vector3>(scene, "Spot", square) * size);
    }

    private static T GetStatic<T>(Assembly assembly, string typeName, string name)
        => GetStatic<T>(assembly.GetType($"{Namespace}.{typeName}") ?? throw new InvalidDataException($"The plugin has no {typeName}."), name);

    private static T GetStatic<T>(Type type, string name)
        => (type.GetField(name, AllMembers)?.GetValue(null) ?? type.GetProperty(name, AllMembers)?.GetValue(null)) is T value
            ? value
            : throw new InvalidDataException($"{type.Name} has no {name} of the expected kind.");

    private static T Call<T>(object owner, string name, params object?[] arguments)
    {
        var method = owner.GetType().GetMethods(AllMembers).FirstOrDefault(method => method.Name == name && Fits(method.GetParameters()))
                     ?? throw new InvalidDataException($"{owner.GetType().Name} has no {name} that can be used.");
        return method.Invoke(owner, arguments) is var result && result is T or null
            ? (T)result!
            : throw new InvalidDataException($"{name} does not give what was expected.");

        bool Fits(ParameterInfo[] parameters)
            => parameters.Length == arguments.Length
               && parameters.Zip(arguments).All(pair => pair.Second == null ? !pair.First.ParameterType.IsValueType : pair.First.ParameterType.IsInstanceOfType(pair.Second));
    }
}
