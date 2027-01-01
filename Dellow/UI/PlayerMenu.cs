using Dalamud.Plugin.Services;
using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Dellow.UI;

/// <summary> Opens the menu that the game has for a right click on another player, without targeting them. </summary>
internal sealed class PlayerMenu : IDisposable
{
    private const string MenuName = "ContextMenu";
    // It takes a few frames until the menu is there.
    private const int MaximumFrames = 20;

    private uint _entityId;
    private bool _isOpening;
    private int _frames;
    private Vector2 _windowStart;
    private Vector2 _windowEnd;
    private Vector2 _mouse;

    public PlayerMenu()
        => Svc.Framework.Update += OnUpdate;

    public void Dispose()
        => Svc.Framework.Update -= OnUpdate;

    /// <summary> The menu of the game is always behind the windows of plugins, so it goes next to the one that it is opened from. </summary>
    public void Open(IGameObject person, Vector2 windowStart, Vector2 windowSize)
    {
        var origin = ImGuiHelpers.MainViewport.Pos;
        (_entityId, _isOpening, _frames) = (person.EntityId, true, MaximumFrames);
        (_windowStart, _windowEnd, _mouse) = (windowStart - origin, windowStart + windowSize - origin, ImGui.GetMousePos() - origin);
    }

    private unsafe void OnUpdate(IFramework framework)
    {
        if (_frames <= 0)
            return;

        --_frames;
        try
        {
            if (_isOpening)
            {
                _isOpening = false;
                var person = Svc.Objects.SearchByEntityId(_entityId);
                var agent = AgentHUD.Instance();
                if (!Player.Available || person == null || agent == null)
                    _frames = 0;
                else
                    agent->OpenContextMenuFromTarget((GameObject*)person.Address);
                return;
            }

            var menu = (AtkUnitBase*)Svc.GameGui.GetAddonByName(MenuName).Address;
            if (menu == null || !menu->IsVisible || !menu->IsReady)
                return;

            _frames = 0;
            Place(menu);
        }
        catch (Exception ex)
        {
            _frames = 0;
            PluginLog.Error($"[Targeters] The menu of a player could not be opened: {ex}");
            Notify.Error("The menu of this player could not be opened.");
        }
    }

    private unsafe void Place(AtkUnitBase* menu)
    {
        ushort width, height;
        menu->GetSize(&width, &height, true);
        var screen = ImGuiHelpers.MainViewport.Size;
        // On the right if there is room, and otherwise on the left.
        var x = _windowEnd.X + width <= screen.X ? _windowEnd.X : _windowStart.X - width;
        if (x < 0f)
            return;

        var y = Math.Clamp(_mouse.Y, 0f, Math.Max(screen.Y - height, 0f));
        menu->SetPosition((short)x, (short)y);
    }
}
