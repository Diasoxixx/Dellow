namespace Dellow.Integrations;

/// <summary> What a sync plugin has for someone near. </summary>
/// <param name="Version"> Another object when the look has changed. Some plugins give another one each time. </param>
/// <param name="Read"> Gets the whole look, or null. Can be used on any thread. </param>
public sealed record ShownLook(object Version, Func<object?> Read);
