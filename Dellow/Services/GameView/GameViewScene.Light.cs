namespace Dellow.Services.GameView;

/// <summary> The lights of a portrait. Colors and brightness are 0 to 255, angles are in degrees from -180 to 180. </summary>
internal readonly record struct GameViewLight(
    (byte Red, byte Green, byte Blue) Color, byte Brightness, short VerticalAngle, short HorizontalAngle,
    (byte Red, byte Green, byte Blue) AmbientColor, byte AmbientBrightness);

internal sealed unsafe partial class GameViewScene
{
    /// <summary> Whether the lights can be changed. </summary>
    public bool HasStudioLight => _portrait != null;

    /// <summary> The lights as they are now, or null without studio light or before the character is there. </summary>
    public GameViewLight? GetLight()
        => GetPortrait() is var portrait && portrait != null && _wasReady
            ? new GameViewLight(
                (portrait->DirectionalLightingColorRed, portrait->DirectionalLightingColorGreen, portrait->DirectionalLightingColorBlue),
                portrait->DirectionalLightingBrightness, portrait->DirectionalLightingVerticalAngle,
                portrait->DirectionalLightingHorizontalAngle,
                (portrait->AmbientLightingColorRed, portrait->AmbientLightingColorGreen, portrait->AmbientLightingColorBlue),
                portrait->AmbientLightingBrightness)
            : null;

    /// <summary> Only has to be called when something changes. Returns false without studio light or before the character is there. </summary>
    public bool SetLight(GameViewLight light)
    {
        var portrait = GetPortrait();
        if (portrait == null || !_wasReady)
            return false;

        portrait->SetDirectionalLightingColor(light.Color.Red, light.Color.Green, light.Color.Blue);
        portrait->SetDirectionalLightingBrightness(light.Brightness);
        portrait->SetDirectionalLightingAngle(light.VerticalAngle, light.HorizontalAngle);
        portrait->SetAmbientLightingColor(light.AmbientColor.Red, light.AmbientColor.Green, light.AmbientColor.Blue);
        portrait->SetAmbientLightingBrightness(light.AmbientBrightness);
        return true;
    }
}
