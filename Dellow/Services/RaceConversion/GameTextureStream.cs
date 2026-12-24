using Lumina;
using Lumina.Data;
using Lumina.Data.Structs;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// Reads the textures of the game that Lumina cannot. It trusts the size in front of a file, which seems to be too small
/// for textures with several layers, so this lets the result grow instead.
/// </summary>
internal sealed class GameTextureStream(FileInfo file) : SqPackStream(file)
{
    // A bit more than the largest block, which has a size of 16 bits.
    private const int BufferSize = 1 << 17;
    private const int LevelSize = 5 * sizeof(uint);

    /// <summary> The content of a texture, or null if the game has none with this path. </summary>
    public static byte[]? Read(GameData game, string gamePath)
    {
        if (GameData.ParseFilePath(gamePath) is not { } path
            || !game.Repositories.TryGetValue(path.Repository, out var repository)
            || !Repository.CategoryNameToIdMap.TryGetValue(path.Category, out var categoryId)
            || !repository.Categories.TryGetValue(categoryId, out var categories))
            return null;

        foreach (var category in categories)
            if (category.TryGetFileDatOffset(path, out var dataFileId, out var offset))
            {
                using var stream = new GameTextureStream(category.DatFiles[dataFileId].File);
                return stream.Read(offset);
            }

        return null;
    }

    internal byte[] Read(long offset)
    {
        var info = GetFileMetadata(offset);
        if (info.Type != FileType.Texture)
            throw new InvalidDataException("The file is not a texture.");

        var levels = new (uint Offset, uint BlockCount)[info.NumberOfBlocks];
        var levelsStart = BaseStream.Position;
        for (var i = 0; i < levels.Length; ++i)
        {
            BaseStream.Position = levelsStart + i * LevelSize;
            levels[i].Offset = Reader.ReadUInt32();
            BaseStream.Position += 3 * sizeof(uint);
            levels[i].BlockCount = Reader.ReadUInt32();
        }

        // The sizes of all blocks follow after the levels. The header of the texture is not compressed.
        var sizesPosition = levelsStart + levels.Length * LevelSize;
        var start = offset + info.Size;
        var result = new MemoryStream();
        if (levels.Length > 0)
        {
            BaseStream.Position = start;
            result.Write(Reader.ReadBytes(checked((int)levels[0].Offset)));
        }

        var buffer = new byte[BufferSize];
        using var block = new MemoryStream(buffer);
        foreach (var level in levels)
        {
            var position = start + level.Offset;
            for (var i = 0u; i < level.BlockCount; ++i)
            {
                block.Position = 0;
                var size = ReadFileBlock(position, block, buffer);
                result.Write(buffer, 0, checked((int)size));

                BaseStream.Position = sizesPosition;
                position += Reader.ReadUInt16();
                sizesPosition += sizeof(ushort);
            }
        }

        return result.ToArray();
    }
}
