using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;

namespace Dellow.Services.ModelViewer;

/// <summary> A picture that is pressed onto a model while it is drawn, without changing any texture. </summary>
/// <param name="Picture"> Light that is multiplied with the opacity already. </param>
/// <param name="GearPath"> The path of the model that it is on, or null for skin. </param>
/// <param name="IsOnBothSides"> Whether the texture below has the same place for the left and the right side of the body. </param>
public readonly record struct ViewerStamp(ViewerTexture Picture, string? GearPath, StampProjection Projection, bool IsOnBothSides);

/// <summary>
/// Where a point is below a picture: everything that it covers is between -1 and 1. The layout has to match the one in the shader.
/// </summary>
/// <param name="Right"> Leads from the middle to the edge of the picture, divided by the square of its length, like the next two. </param>
/// <param name="Forward"> Away from the surface. </param>
/// <param name="Normal"> The same direction with the length of one. </param>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct StampProjection(Vector4 Position, Vector4 Right, Vector4 Up, Vector4 Forward, Vector4 Normal);

public sealed unsafe partial class ModelRenderer
{
    public const int MaximumStamps = 8;
    private const int StampConstantsSlot = 6;
    private const int StampPicturesSlot = 21;
    private const int StampSamplerSlot = 4;
    // What a material can have pictures for. Every piece of gear has its own number after these.
    private const int NoStamps = 0;
    private const int SkinStamps = 1;

    [System.Runtime.CompilerServices.InlineArray(MaximumStamps)]
    private struct StampProjections
    {
        private StampProjection _first;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StampConstants
    {
        public Vector4 Count;
        public StampProjections Stamps;
    }

    private readonly Dictionary<string, int> _gearNumbers = new(StringComparer.OrdinalIgnoreCase);
    private ViewerStamp[] _stamps = [];
    private readonly nint[] _stampPictures = new nint[MaximumStamps];
    private bool _areStampsNew = true;

    /// <summary> Puts pictures on the model. They stay for the next one. </summary>
    /// <param name="stamps"> From the lowest to the highest one. </param>
    /// <returns> Whether anything changed, so that it has to be drawn again. </returns>
    public bool SetStamps(IEnumerable<ViewerStamp> stamps)
    {
        ViewerStamp[] next = [.. stamps.Take(MaximumStamps)];
        if (next.AsSpan().SequenceEqual(_stamps))
            return false;

        _stamps = next;
        _areStampsNew = true;
        return true;
    }

    private int GetStampNumber(ViewerMesh mesh)
    {
        if (mesh.TakesSkinPictures)
            return SkinStamps;
        if (!mesh.TakesGearPictures)
            return NoStamps;

        if (!_gearNumbers.TryGetValue(mesh.ModelPath, out var number))
            _gearNumbers[mesh.ModelPath] = number = SkinStamps + 1 + _gearNumbers.Count;
        return number;
    }

    private void UpdateStamps(ID3D11DeviceContext* context)
    {
        if (!_areStampsNew)
            return;

        _areStampsNew = false;
        var constants = new StampConstants();
        var count = 0;
        Array.Clear(_stampPictures);
        foreach (var stamp in _stamps)
        {
            if ((stamp.GearPath == null ? SkinStamps : _gearNumbers.GetValueOrDefault(stamp.GearPath)) is not (> NoStamps and var number))
                continue;

            try
            {
                _stampPictures[count] = GetTexture(stamp.Picture, CreateTexture);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] A picture could not be put on the model: {ex}");
                continue;
            }

            constants.Stamps[count++] = stamp.Projection with
            {
                Position = stamp.Projection.Position with { W = number }, Up = stamp.Projection.Up with { W = stamp.IsOnBothSides ? 1f : 0f }
            };
        }

        constants.Count = new Vector4(count);
        context->UpdateSubresource((ID3D11Resource*)Own.StampConstants.Get(), 0, null, &constants, 0, 0);
    }

    private void BindStamps(ID3D11DeviceContext* context)
    {
        context->PSSetConstantBuffers(StampConstantsSlot, 1, Own.StampConstants.GetAddressOf());
        context->PSSetSamplers(StampSamplerSlot, 1, Own.StampSampler.GetAddressOf());
        fixed (nint* pictures = _stampPictures)
            context->PSSetShaderResources(StampPicturesSlot, MaximumStamps, (ID3D11ShaderResourceView**)pictures);
    }

    /// <summary> Pictures are still needed when there is another model. </summary>
    private void KeepStampPictures()
    {
        foreach (var stamp in _stamps)
            if (_knownTextures.TryGetValue(stamp.Picture, out var texture))
                texture.IsUsed = true;
        _areStampsNew = true;
    }

    private void CreateStampResources()
    {
        var sampler = D3D11_SAMPLER_DESC.DEFAULT;
        sampler.Filter = D3D11_FILTER.D3D11_FILTER_ANISOTROPIC;
        sampler.MaxAnisotropy = 8;
        // There is nothing around the picture, which makes its edges smooth.
        sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_BORDER;
        for (var i = 0; i < 4; ++i)
            sampler.BorderColor[i] = 0f;
        Check(Own.Device.Get()->CreateSamplerState(&sampler, Own.StampSampler.GetAddressOf()));
        var constants = new StampConstants();
        Own.StampConstants = CreateBuffer(new ReadOnlySpan<StampConstants>(ref constants),
            D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, D3D11_USAGE.D3D11_USAGE_DEFAULT);
    }
}
