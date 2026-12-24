using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.System.Memory;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using System.Runtime.InteropServices;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace Dellow.Services.GameView;

/// <summary> Where the game looks at the character from. In meters and radians, around the feet of the character. </summary>
internal readonly record struct GameViewCamera(Vector3 Target, float Yaw, float Pitch, float Distance, float FieldOfView);

/// <summary>
/// A character that only exists in a picture, drawn by the game itself. Only for the main thread, and only during the
/// update of the game: the game may be using the character while windows are drawn.
/// </summary>
internal sealed unsafe partial class GameViewScene : IDisposable
{
    // The game has eight places for pictures of characters. The last two are only used by the portraits of a full party,
    // and Penumbra does not treat them as the own character.
    private const uint LastPlace = 7;
    private const uint FirstPlace = 6;
    private const uint FirstClientObject = 0xF0;
    private const int FirstObjectIndex = 440;
    private const uint ReadyState = 6;
    private const ushort MahjongTerritory = 831;
    private const string MahjongAddon = "EmjIntro";
    private const ulong Alignment = 0x10;
    // The first picture can still be the one of whoever had the place before.
    private const int FramesUntilPicture = 3;
    private const int FramesBetweenCharacters = 3;
    private static readonly TimeSpan LoadingTimeout = TimeSpan.FromSeconds(30);

    /// <summary> The next character for a place, once the old one is gone. </summary>
    private sealed record PendingRestart(uint Place, CharaViewModelData ModelData, bool HasStudioLight);

    private PendingRestart? _restart;
    private int _framesUntilRestart;

    // Both point to the same character. The portrait is only there if it is lit like in a studio.
    private CharaView* _view;
    private CharaViewPortrait* _portrait;
    private nint _character;
    private uint _place;
    private uint _frame;
    private int _readyFrames;
    private bool _wasReady;
    private bool _hadCamera;
    private DateTime _started;
    private bool _isStopping;
    // Something did not work as expected, so that trying again could crash the game.
    private bool _isBroken;
    private string? _interruption;
    private readonly GameViewTextureReference _texture = new();
    private readonly GameViewBackdrop _backdrop = new();

    public GameViewScene()
    {
        Svc.ClientState.TerritoryChanged += OnTerritoryChanged;
        Svc.ClientState.Logout += OnLogout;
    }

    /// <summary>
    /// Raised before the character is removed, so that others can take their things off of it. There is no character
    /// anymore if the game replaced it.
    /// </summary>
    public event Action? Stopping;

    /// <summary> Why it does not work right now, or null. </summary>
    public string? Problem { get; private set; }

    /// <summary> Whether starting again is pointless until the plugin is loaded again. </summary>
    public bool IsBroken => _isBroken;

    /// <summary> Whether a place of the game is taken, even if nothing can be seen yet. </summary>
    public bool IsStarted => _view != null || _restart != null;

    /// <summary> The place in the object table, or null without a character. </summary>
    public int? ObjectIndex => HasCharacter ? GetObjectIndex(_place) : null;

    /// <summary> Whether there is a character that looks can be put on. </summary>
    public bool HasCharacter => GetCharacter() != null;

    /// <summary> Whether the game has finished making the character, its camera and its picture. </summary>
    public bool IsReady => _wasReady && _restart == null && HasCharacter;

    /// <summary> Whether the picture shows the character. </summary>
    public bool HasPicture => _view != null && _readyFrames >= FramesUntilPicture && Picture != nint.Zero;

    /// <summary> Can be different in every frame, so do not keep it. </summary>
    public nint Picture => _view != null ? _texture.Get(GetTexture()) : nint.Zero;

    public Vector2 PictureSize => GetTexture() is var texture && texture != null
        ? new Vector2(texture->ActualWidth, texture->ActualHeight)
        : Vector2.Zero;

    /// <summary> The part of the texture that is used. </summary>
    public Vector2 PictureEnd => GetTexture() is var texture && texture != null && texture->AllocatedWidth > 0 && texture->AllocatedHeight > 0
        ? new Vector2((float)texture->ActualWidth / texture->AllocatedWidth, (float)texture->ActualHeight / texture->AllocatedHeight)
        : Vector2.One;

    private const int GBufferCount = 5;
    // Textures of these windows that are not known yet follow each of the known lists. One of them says how far away things are.
    private const int OtherCount = 8;
    private const int SemitransparentOtherCount = 9;

    /// <summary> The number of <see cref="GetBuffers"/>. </summary>
    public const int BufferCount = GBufferCount + OtherCount + GBufferCount + SemitransparentOtherCount;

    /// <summary> Shows a bright wall behind the character instead of nothing. </summary>
    public bool HasBrightWall
    {
        get => _backdrop.IsTesting;
        set => _backdrop.IsTesting = value;
    }

    /// <summary>
    /// The pictures that the game makes on the way to the finished one: first for solid things, then for see-through ones. All
    /// windows with a character share them. Only good until the end of the frame.
    /// </summary>
    public GameViewPicture[] GetBuffers()
    {
        var result = new GameViewPicture[BufferCount];
        var manager = RenderTargetManager.Instance();
        if (_view == null || manager == null)
            return result;

        var number = 0;
        Span<FFXIVClientStructs.Interop.Pointer<Texture>> solid = manager->CharaViewGBuffers;
        Span<FFXIVClientStructs.Interop.Pointer<Texture>> soft = manager->CharaViewSemitransparentGBuffers;
        AddAll((Texture**)Unsafe.AsPointer(ref solid[0]), GBufferCount + OtherCount);
        AddAll((Texture**)Unsafe.AsPointer(ref soft[0]), GBufferCount + SemitransparentOtherCount);
        return result;

        void AddAll(Texture** textures, int count)
        {
            for (var i = 0; i < count; ++i)
                Add(textures[i]);
        }

        void Add(Texture* texture)
        {
            if (texture != null && texture->D3D11ShaderResourceView != null && texture->AllocatedWidth > 0 && texture->AllocatedHeight > 0)
                result[number] = new GameViewPicture((nint)texture->D3D11ShaderResourceView,
                    new Vector2((float)texture->ActualWidth / texture->AllocatedWidth, (float)texture->ActualHeight / texture->AllocatedHeight));
            ++number;
        }
    }

    /// <summary> Takes one of the places of the game for pictures. Returns false and sets the problem if none is free. </summary>
    public bool Start(byte race, byte gender)
        => Start(race, gender, false);

    /// <param name="hasStudioLight">
    /// Uses the scene of portraits, which has lights that can be changed. The normal one is known to work in other plugins.
    /// </param>
    public bool Start(byte race, byte gender, bool hasStudioLight)
    {
        if (_isBroken)
            return false;

        Stop();
        Problem = null;
        _interruption = null;
        try
        {
            if (GetObstacle() is { } obstacle)
            {
                Problem = obstacle;
                return false;
            }

            if (FindFreePlace() is not { } place)
            {
                Problem = "The game is using all of its character pictures. Close other windows that show a character.";
                return false;
            }

            Create(place, new CharaViewModelData { CustomizeData = CreateCustomize(race, gender) }, hasStudioLight);
            return true;
        }
        catch (Exception ex)
        {
            Break("The game could not make a picture of the character", ex);
            return false;
        }
    }

    /// <summary>
    /// Makes the character again from the start, at the same place and with this on. Everything that other plugins set for
    /// the place is then used for it. It takes a few frames, without a character in between.
    /// Returns false and sets the problem if that is not possible.
    /// </summary>
    public bool Restart(in CharaViewModelData modelData)
    {
        if (_isBroken || !HasCharacter)
        {
            Problem ??= "There is no character in the picture anymore.";
            return false;
        }

        // Not in the middle of everything that others still do with the character in this frame.
        _restart = new PendingRestart(_place, modelData, _portrait != null);
        return true;
    }

    /// <summary> Takes the old character away, gives the game a moment to finish that, and then makes the new one. </summary>
    private void UpdateRestart(PendingRestart restart)
    {
        if (_view != null)
        {
            Release();
            _framesUntilRestart = FramesBetweenCharacters;
            return;
        }

        if (--_framesUntilRestart > 0)
            return;

        _restart = null;
        if (GetClientObject(restart.Place) != null || Svc.Objects[GetObjectIndex(restart.Place)] != null)
        {
            Interrupt("The game needed the place of the character for something else.");
            return;
        }

        Create(restart.Place, restart.ModelData, restart.HasStudioLight);
    }

    /// <summary> Has to be called in every frame of the game while the picture is shown. </summary>
    /// <param name="size"> The size in which the picture is shown. It only decides how wide the view is. </param>
    /// <param name="lens"> Which part of that view the picture shows. </param>
    public void Update(GameViewCamera camera, Vector2 size, GameViewLens lens)
    {
        if (!IsStarted)
            return;

        try
        {
            // This also has to come first, because the game could have replaced the character by one of its own.
            if ((_interruption ?? GetObstacle()) is { } obstacle)
            {
                Interrupt(obstacle);
                return;
            }

            if (_view != null && !OwnsPlace())
            {
                Interrupt("The game needed the place of the character for something else.");
                return;
            }

            if (_restart is { } restart)
            {
                UpdateRestart(restart);
                return;
            }

            _view->Render(++_frame);
            if (!OwnsPlace())
            {
                Interrupt("The character of the picture went away.");
                return;
            }

            _backdrop.Hide(_place);
            ApplyCamera(camera, size, lens);
            UpdateWeapon();
            UpdateReadiness();
        }
        catch (Exception ex)
        {
            Break("The game could not draw the character", ex);
        }
    }

    public NativeCharacter* GetCharacter()
        => _view != null && OwnsPlace() ? (NativeCharacter*)_character : null;

    public ICharacter? GetActor()
        => GetCharacter() is var character && character != null
           && Svc.Objects[GetObjectIndex(_place)] is ICharacter actor && actor.Address == (nint)character
            ? actor
            : null;

    /// <summary> The scene with everything that portraits can do, or null without studio light. </summary>
    public CharaViewPortrait* GetPortrait()
        => GetCharacter() != null ? _portrait : null;

    public void Stop()
    {
        if (!IsStarted || _isStopping)
            return;

        if (!Svc.Framework.IsInFrameworkUpdateThread)
        {
            Svc.Framework.RunOnFrameworkThread(Stop).GetAwaiter().GetResult();
            return;
        }

        _isStopping = true;
        try
        {
            try
            {
                Stopping?.Invoke();
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Game view] Could not take everything off of the character: {ex}");
            }

            _restart = null;
            if (_view != null)
                Release();
        }
        catch (Exception ex)
        {
            _isBroken = true;
            Problem = "The game view could not be closed properly. Restart the game before using it again.";
            PluginLog.Error($"[Game view] {Problem} {ex}");
        }
        finally
        {
            _isStopping = false;
        }
    }

    public void Dispose()
    {
        Svc.ClientState.TerritoryChanged -= OnTerritoryChanged;
        Svc.ClientState.Logout -= OnLogout;
        Stop();
        _texture.Dispose();
        _backdrop.Dispose();
    }

    private void OnTerritoryChanged(uint territory)
        => _interruption = "The game view was closed because the zone changed.";

    private void OnLogout(int type, int code)
    {
        _interruption = "The game view only works while logged in.";
        // There may be no more updates before everything is taken apart.
        if (Svc.Framework.IsInFrameworkUpdateThread)
            Interrupt(_interruption);
    }

    private void Create(uint place, CharaViewModelData model, bool hasStudioLight)
    {
        var space = IMemorySpace.GetUISpace();
        var size = hasStudioLight ? (ulong)sizeof(CharaViewPortrait) : (ulong)sizeof(CharaView);
        var memory = space == null ? null : space->Malloc(size, Alignment);
        if (memory == null)
            throw new InvalidOperationException("There is no memory for the picture.");

        NativeMemory.Clear(memory, (nuint)size);
        if (hasStudioLight)
            ((CharaViewPortrait*)memory)->Ctor();
        else
            ((CharaView*)memory)->Ctor();

        // From here on, stopping gives everything back.
        _view = (CharaView*)memory;
        _portrait = hasStudioLight ? (CharaViewPortrait*)memory : null;
        _place = place;
        _character = nint.Zero;
        _frame = 0;
        _readyFrames = 0;
        _wasReady = false;
        _hadCamera = false;
        _started = DateTime.UtcNow;
        if (hasStudioLight)
            SetUpPortrait(place, model.CustomizeData);
        else
            _view->Initialize(null, place, 0);

        _character = (nint)GetClientObject(place);
        if (_character == nint.Zero || _view->ClientObjectIndex != place || _view->ClientObjectId != FirstClientObject + place)
            throw new InvalidOperationException("The game did not make the expected character.");

        if (hasStudioLight)
            return;

        _view->SetModelData(&model);
    }

    private void SetUpPortrait(uint place, FFXIVClientStructs.FFXIV.Client.Game.Character.CustomizeData customize)
    {
        var data = CharaViewCharacterData.Create();
        if (data == null)
            throw new InvalidOperationException("There is no memory for the character.");

        try
        {
            data->CustomizeData = customize;
            // Portraits need a class for their poses.
            data->ClassJobId = 1;
            _portrait->Setup(place, data, null, 0, 0);
        }
        finally
        {
            IMemorySpace.Free(data, (ulong)sizeof(CharaViewCharacterData));
        }
    }

    /// <summary> An ordinary character in underwear, until the look is put on it. </summary>
    private static FFXIVClientStructs.FFXIV.Client.Game.Character.CustomizeData CreateCustomize(byte race, byte gender)
    {
        // Hyur are the first of eight races, with two clans each.
        race = race is >= 1 and <= 8 ? race : (byte)1;
        return new FFXIVClientStructs.FFXIV.Client.Game.Character.CustomizeData
        {
            Race = race,
            Sex = (byte)(gender == 1 ? 1 : 0),
            BodyType = 1,
            Height = 50,
            Tribe = (byte)(race * 2 - 1),
            Face = 1,
            Hairstyle = 1,
            MuscleMass = 50,
            TailShape = 1,
            BustSize = 50
        };
    }

    private void Release()
    {
        var view = _view;
        var size = _portrait != null ? (ulong)sizeof(CharaViewPortrait) : (ulong)sizeof(CharaView);
        // Closing removes whatever character has the place, which must not be one of the game.
        if (_character != nint.Zero && !OwnsObject())
            view->ClientObjectId = uint.MaxValue;

        // Not tried again if it fails. It is better to lose a bit of memory than to free something twice.
        _view = null;
        _portrait = null;
        _character = nint.Zero;
        _readyFrames = 0;
        _texture.Forget();
        _backdrop.Restore();
        view->Release();
        view->Dtor(0);
        IMemorySpace.Free(view, size);
    }

    private void Interrupt(string problem)
    {
        Stop();
        if (!_isBroken)
            Problem = problem;
    }

    private void Break(string text, Exception exception)
    {
        PluginLog.Error($"[Game view] {text}: {exception}");
        _isBroken = true;
        Stop();
        Problem = $"{text}: {exception.Message}";
    }

    private void UpdateReadiness()
    {
        _texture.Update();
        var draw = ((NativeCharacter*)_character)->DrawObject;
        if (_view->State == ReadyState && !_view->CharacterDataCopied && !_view->CharacterLoaded && draw != null && HasCamera())
        {
            _hadCamera = true;
            if (!_wasReady)
                PluginLog.Information($"[Game view] The picture has {PictureSize.X}x{PictureSize.Y} pixels{(GetTexture() is var texture && texture != null ? $" as {texture->TextureFormat}" : "")}.");
            _wasReady = true;
            ++_readyFrames;
            return;
        }

        // Changing clothes makes a new model, which is not worth hiding the picture for.
        if (!_wasReady && DateTime.UtcNow - _started > LoadingTimeout)
            Interrupt($"The game did not finish loading the character (step {_view->State}).");
    }

    /// <summary> Whether the place still has the character and the camera that were made for it. </summary>
    private bool OwnsPlace()
    {
        if (_view == null || _character == nint.Zero || (nint)GetClientObject(_place) != _character
            || _view->ClientObjectIndex != _place || _view->ClientObjectId != FirstClientObject + _place)
            return false;

        // The portraits of a party replace whatever is there, maybe with a character at the same address.
        if (IsActive(AgentId.BannerParty) || IsActive(AgentId.BannerMIP))
            return false;

        // The same goes for others, but they have their own camera.
        return !_hadCamera || HasCamera();
    }

    /// <summary>
    /// Whether the character itself is still ours. When the portraits of a party open, it is until the game replaces it, and
    /// nobody else would remove it. The camera tells whether that has happened.
    /// </summary>
    private bool OwnsObject()
        => OwnsPlace() || ((nint)GetClientObject(_place) == _character && _view->ClientObjectId == FirstClientObject + _place
                                                                    && _hadCamera && HasCamera());

    private bool HasCamera()
    {
        var manager = OffscreenRenderingManager.Instance();
        return manager != null && _view->Camera != null && _view->Camera->RenderCamera != null
               && manager->Cameras[(int)_place].Value == _view->Camera->RenderCamera;
    }

    private static uint? FindFreePlace()
    {
        for (var place = LastPlace; place >= FirstPlace; --place)
            if (GetClientObject(place) == null && Svc.Objects[GetObjectIndex(place)] == null)
                return place;
        return null;
    }

    private static NativeCharacter* GetClientObject(uint place)
    {
        var manager = ClientObjectManager.Instance();
        return manager == null ? null : manager->GetObjectByIndex((ushort)(FirstClientObject + place));
    }

    private static int GetObjectIndex(uint place)
        => FirstObjectIndex + (int)place;

    /// <summary> Why the game could need the places itself, or cannot make pictures. </summary>
    private static string? GetObstacle()
    {
        if (!Svc.ClientState.IsLoggedIn || Svc.Objects.LocalPlayer == null)
            return "The game view only works while logged in.";
        if (RenderTargetManager.Instance() == null || OffscreenRenderingManager.Instance() == null)
            return "The game is not ready to make pictures.";
        // These show whole parties, and Penumbra would give their mods to the character.
        if (Svc.ClientState.IsPvPExcludingDen)
            return "The game view does not work during PvP.";
        if (Svc.ClientState.TerritoryType == MahjongTerritory || Svc.GameGui.GetAddonByName(MahjongAddon) != nint.Zero)
            return "The game view does not work during Mahjong.";
        if (IsActive(AgentId.BannerParty) || IsActive(AgentId.BannerMIP) || IsActive(AgentId.BannerEditor))
            return "Close the portraits to use the game view.";
        return null;
    }

    private static bool IsActive(AgentId id)
    {
        var module = AgentModule.Instance();
        var agent = module == null ? null : module->GetAgentByInternalId(id);
        return agent != null && agent->IsAgentActive();
    }

    private Texture* GetTexture()
    {
        var manager = RenderTargetManager.Instance();
        return _view == null || manager == null ? null : manager->GetCharaViewTexture(_place);
    }
}
