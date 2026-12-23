namespace Dellow.Services;

public interface IActorService
{
    List<ICharacter> GetSelectableActors();

    /// <summary> The name that Brio shows in GPose, or the name of the character. </summary>
    string GetDisplayName(ICharacter actor);

    /// <summary> Whether it has a human model, unlike minions, mounts and monsters. </summary>
    bool IsPerson(ICharacter actor);
}