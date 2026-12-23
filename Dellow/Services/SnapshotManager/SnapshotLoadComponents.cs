namespace Dellow.Services.SnapshotManager;

[Flags]
public enum SnapshotLoadComponents
{
    None = 0,
    Files = 1 << 0,
    Glamourer = 1 << 1,
    CustomizePlus = 1 << 2,
    All = Files | Glamourer | CustomizePlus
}

/// <summary> The part of a look that is loaded. Everything outside of it stays as the character currently has it. </summary>
public enum SnapshotLookPart
{
    All,

    /// <summary> Gear, accessories and weapons. </summary>
    Outfit,

    /// <summary> Face, hair, body and Customize+. </summary>
    Character
}
