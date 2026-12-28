using System.Text;
using System.Threading;

namespace Dellow.Services.BoardGames;

/// <summary>
/// Tells whether both players at a board belong to the same person, who runs the game twice on one computer. Each game puts up a
/// sign that only programs on this computer can see. Windows takes it away when the game closes.
/// </summary>
public sealed class OwnPlayers : IDisposable
{
    private string _name = string.Empty;
    private Mutex? _sign;

    /// <summary> Whether the developer plays, see <see cref="DeveloperKey"/>. The other player is then on another computer. </summary>
    public bool IsDeveloper { get; set; }

    /// <summary> Puts up the sign for the character of this game. An empty name takes it away. </summary>
    public void Show(string name)
    {
        if (_name == name)
            return;

        _sign?.Dispose();
        _sign = null;
        _name = string.Empty;
        if (name.Length == 0)
            return;

        _sign = new Mutex(false, GetSignName(name));
        _name = name;
    }

    /// <summary> Whether another game on this computer has put up a sign for that character. </summary>
    public bool IsOther(string name)
    {
        if (name.Length == 0 || name == _name || !Mutex.TryOpenExisting(GetSignName(name), out var sign))
            return false;

        sign.Dispose();
        return true;
    }

    private static string GetSignName(string name)
        => $@"Local\Dellow-Board-{Convert.ToHexString(Encoding.UTF8.GetBytes(name))}";

    public void Dispose()
        => Show(string.Empty);
}
