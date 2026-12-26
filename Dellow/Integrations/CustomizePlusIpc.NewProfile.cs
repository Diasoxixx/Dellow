using System.Collections;
using System.Reflection;

namespace Dellow.Integrations;

public sealed partial class CustomizePlusIpc
{
    // The folder in the lists of Customize+.
    private const string NewProfileFolder = "Dellow/";

    /// <summary>
    /// Adds a template and a profile to the ones of the user, and turns it on for their character with a higher priority than
    /// their other profiles. The interface of Customize+ cannot do that, so its own services are used, in the way in which it
    /// adds the profile of a character pack. Only for the main thread.
    /// </summary>
    /// <returns> Whether the profile is new. If it was added before, that one is turned on again. </returns>
    public bool AddProfileToPlayer(string profileJson, string name)
    {
        InitializeReflection();
        if (_profileManager == null || _templateManager == null || _gameObjectService == null
            || _ipcProfileFromFullProfileMethod == null)
            throw new NotSupportedException("This version of Customize+ does not work with it.");

        var assembly = _profileManager.GetType().Assembly;
        var player = Call(_gameObjectService, "GetCurrentPlayerActorIdentifier")!;
        if (Get(player, "IsValid") is not true)
            throw new InvalidOperationException("Your character is not in the game.");

        var ipcProfileType = GetRequiredType(assembly, "CustomizePlus.Api.Data.IPCCharacterProfile");
        var ipcProfile = JsonConvert.DeserializeObject(profileJson, ipcProfileType)
                         ?? throw new InvalidDataException("The profile could not be read.");
        var toFullProfile = ipcProfileType.GetMethod("ToFullProfile", BindingFlags.Static | BindingFlags.Public)
                            ?? throw new MissingMethodException(ipcProfileType.Name, "ToFullProfile");
        var fullProfile = (System.Runtime.CompilerServices.ITuple)toFullProfile.Invoke(null, [ipcProfile, false])!;
        var bones = (IDictionary)Get(fullProfile[1]!, "Bones")!;
        // Customize+ does not save these, so a profile that was added before does not have them.
        foreach (var bone in bones.Keys.Cast<object>().Where(bone => Call(bones[bone]!, "IsEdited", false) is false).ToList())
            bones.Remove(bone);
        if (bones.Count == 0)
            throw new InvalidDataException("The profile does not change anything.");

        // Slashes would make more folders.
        name = name.Replace('/', '-');
        var profile = FindProfile(name, GetIpcProfileJson(fullProfile[0]!));
        var isNew = profile == null;
        if (profile == null)
        {
            object? template = null;
            try
            {
                template = Call(_templateManager, "Create", NewProfileFolder + name, bones, true)!;
                profile = Call(_profileManager, "Create", NewProfileFolder + name, true)!;
                Call(_profileManager, "AddTemplate", profile, template);
            }
            catch
            {
                // Nothing half finished should stay in the lists.
                if (profile != null)
                    Call(_profileManager, "Delete", profile);
                if (template != null)
                    Call(_templateManager, "Delete", template);
                throw;
            }
        }

        // Does nothing if the character is there already.
        Call(_profileManager, "AddCharacter", profile, player);
        var highest = GetNormalProfiles()
            .Where(other => !ReferenceEquals(other, profile))
            .Select(other => (int)Get(other, "Priority")!)
            .DefaultIfEmpty(0)
            .Max();
        if ((int)Get(profile, "Priority")! <= highest)
            Call(_profileManager, "SetPriority", profile, highest < int.MaxValue ? highest + 1 : highest);
        Call(_profileManager, "SetEnabled", profile, true, false);
        return isNew;
    }

    private object? FindProfile(string name, string profileJson)
        => GetNormalProfiles().FirstOrDefault(profile
            => Get(profile, "Name") is string other && other == name
               && Get(profile, "IsWriteProtected") is false
               && GetIpcProfileJson(profile) == profileJson);

    private string GetIpcProfileJson(object profile)
        => JsonConvert.SerializeObject(_ipcProfileFromFullProfileMethod?.Invoke(null, [profile]), IpcProfileSerializerSettings);

    private List<object> GetNormalProfiles()
        => ((IEnumerable)Get(_profileManager!, "Profiles")!).Cast<object>()
            .Where(profile => Get(profile, "ProfileType")?.ToString() == "Normal")
            .ToList();

    private static Type GetRequiredType(Assembly assembly, string name)
        => assembly.GetType(name) ?? throw new NotSupportedException($"This version of Customize+ has no {name}.");

    private static object? Get(object source, string name)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
        var type = source.GetType();
        if (type.GetProperty(name, flags) is { } property)
            return property.GetValue(source);

        return (type.GetField(name, flags) ?? throw new MissingMemberException(type.Name, name)).GetValue(source);
    }

    /// <summary> Calls the method that takes exactly these values. </summary>
    private static object? Call(object target, string name, params object[] values)
    {
        var method = target.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public).FirstOrDefault(method
                         => method.Name == name && method.GetParameters() is var parameters && parameters.Length == values.Length
                            && parameters.Zip(values).All(pair => pair.First.ParameterType.IsInstanceOfType(pair.Second)))
                     ?? throw new MissingMethodException(target.GetType().Name, name);
        return method.Invoke(target, BindingFlags.DoNotWrapExceptions, null, values, null);
    }
}
