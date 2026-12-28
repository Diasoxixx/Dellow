namespace Dellow.Services.GameView;

/// <summary>
/// Turns off the settings of the game that make its pictures softer, and puts them back. They are kept on the disk in the
/// meantime, since the game could close before that. Only for the main thread.
/// </summary>
internal sealed class GameViewSettings(Configuration configuration)
{
    private static readonly string[] Names = ["AntiAliasing_DX11", "DepthOfField_DX11"];

    private bool _hasFailed;

    /// <summary> Can be called in every frame. </summary>
    public void Update(bool isOff)
    {
        var isChanged = configuration.ChangedGameSettings.Count > 0;
        if (_hasFailed || isOff == isChanged)
            return;

        try
        {
            if (isOff)
                TurnOff();
            else
                Restore();
        }
        catch (Exception ex)
        {
            _hasFailed = true;
            PluginLog.Error($"[Game view] The settings of the game could not be changed: {ex}");
        }
    }

    private void TurnOff()
    {
        // An empty list would look as if nothing had been done, so settings that are off already are in it as well.
        var values = Names.ToDictionary(name => name, name => Svc.GameConfig.System.GetUInt(name));
        PluginLog.Information($"[Game view] Settings of the game before: {string.Join(", ", values.Select(pair => $"{pair.Key} {pair.Value}"))}");
        configuration.ChangedGameSettings = values;
        configuration.SaveNow();
        foreach (var (name, _) in values.Where(pair => pair.Value != 0))
            Svc.GameConfig.System.Set(name, 0u);
    }

    private void Restore()
    {
        foreach (var (name, value) in configuration.ChangedGameSettings)
            // Something else than off was chosen in the meantime, and that counts.
            if (value != 0 && Svc.GameConfig.System.GetUInt(name) == 0)
                Svc.GameConfig.System.Set(name, value);
        configuration.ChangedGameSettings = [];
        configuration.SaveNow();
    }
}
