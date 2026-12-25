using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;

namespace Dellow.Services.ModelViewer;

/// <summary> A shader that is ready for the graphics card. It stays where it is in memory. </summary>
internal sealed unsafe class ShaderCode
{
    private readonly byte[] _data;

    public ShaderCode(ReadOnlySpan<byte> data)
    {
        _data = GC.AllocateUninitializedArray<byte>(data.Length, true);
        data.CopyTo(_data);
    }

    public void* Pointer
        => Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_data));

    public nuint Size
        => (nuint)_data.Length;

    public ReadOnlySpan<byte> Data
        => _data;
}

/// <summary>
/// Turns shaders into what the graphics card needs. That takes seconds for all of them, so the results are kept, also for the
/// next start of the game.
/// </summary>
internal static unsafe class ShaderCache
{
    private const string Extension = ".shader";
    // Each new version of a shader has its own file.
    private const int DaysToKeep = 60;

    private static readonly ConcurrentDictionary<string, Lazy<ShaderCode>> Known = [];

    /// <summary> Where to keep the results, or null to only keep them until the game closes. </summary>
    public static string? Folder { get; set; }

    /// <summary> Can be used from every thread. </summary>
    public static ShaderCode Get(byte[] source, string entryPoint, string target)
    {
        var key = GetKey(source, entryPoint, target);
        var result = Known.GetOrAdd(key, _ => new Lazy<ShaderCode>(() => ReadFile(key) ?? Create(key, source, entryPoint, target)));
        try
        {
            return result.Value;
        }
        catch
        {
            // The next try may work.
            Known.TryRemove(new KeyValuePair<string, Lazy<ShaderCode>>(key, result));
            throw;
        }
    }

    private static string GetKey(byte[] source, string entryPoint, string target)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes($"{entryPoint}|{target}|"));
        hash.AppendData(source);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static ShaderCode Create(string key, byte[] source, string entryPoint, string target)
    {
        var result = Compile(source, entryPoint, target);
        if (Folder is not { } folder)
            return result;

        try
        {
            Directory.CreateDirectory(folder);
            var temporary = Path.Combine(folder, $"{key}.{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(temporary, [.. SHA256.HashData(result.Data), .. result.Data]);
            File.Move(temporary, Path.Combine(folder, key + Extension), true);
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"[Viewer] A shader could not be kept: {ex.Message}");
        }

        return result;
    }

    private static ShaderCode? ReadFile(string key)
    {
        if (Folder is not { } folder)
            return null;

        try
        {
            var file = new FileInfo(Path.Combine(folder, key + Extension));
            if (!file.Exists)
                return null;

            var data = File.ReadAllBytes(file.FullName);
            // The graphics driver must never get a damaged one.
            if (data.Length <= SHA256.HashSizeInBytes
                || !SHA256.HashData(data.AsSpan(SHA256.HashSizeInBytes)).AsSpan().SequenceEqual(data.AsSpan(0, SHA256.HashSizeInBytes)))
                return null;

            if (file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-DaysToKeep / 4d))
                file.LastWriteTimeUtc = DateTime.UtcNow;
            return new ShaderCode(data.AsSpan(SHA256.HashSizeInBytes));
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"[Viewer] A shader could not be read: {ex.Message}");
            return null;
        }
    }

    /// <summary> Removes the ones of old versions, and what is left from a write that did not finish. </summary>
    public static void Clean()
    {
        if (Folder is not { } folder || !Directory.Exists(folder))
            return;

        foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
            if (file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(file.Extension == ".tmp" ? -1 : -DaysToKeep)
                && file.Extension is Extension or ".tmp")
                try
                {
                    file.Delete();
                }
                catch (Exception ex)
                {
                    PluginLog.Debug($"[Viewer] An old shader could not be removed: {ex.Message}");
                }
    }

    private static ShaderCode Compile(byte[] source, string entryPoint, string target)
    {
        const uint optimize = 1 << 15; // D3DCOMPILE_OPTIMIZATION_LEVEL3
        using var result = new ComPtr<ID3DBlob>();
        using var errors = new ComPtr<ID3DBlob>();
        fixed (byte* pointer = source, entry = Encoding.ASCII.GetBytes(entryPoint + '\0'),
               profile = Encoding.ASCII.GetBytes(target + '\0'))
        {
            var status = D3DCompile(pointer, (nuint)source.Length, null, null, null, (sbyte*)entry, (sbyte*)profile, optimize,
                0, result.GetAddressOf(), errors.GetAddressOf());
            if (status.SUCCEEDED)
                return new ShaderCode(new ReadOnlySpan<byte>(result.Get()->GetBufferPointer(), checked((int)result.Get()->GetBufferSize())));

            var message = errors.Get() == null
                ? $"error {(int)status:X8}"
                : Marshal.PtrToStringAnsi((nint)errors.Get()->GetBufferPointer());
            throw new InvalidOperationException($"The shaders of the viewer do not work here: {message}");
        }
    }
}
