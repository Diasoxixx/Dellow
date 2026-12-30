using System.Linq.Expressions;
using System.Reflection;

namespace Dellow.Services.RaceGames;

/// <summary> What is done at the wheel for one step. </summary>
/// <param name="Steer"> 1 is all the way to the left, and -1 to the right. </param>
public readonly record struct RaceControls(float Gas, float Steer, bool Slides, bool BurnsNitro);

/// <summary> How a kart drives at one moment. All lengths are in the units of the track. </summary>
public struct RaceState
{
    /// <summary> How far along the track. </summary>
    public float S;
    /// <summary> How far left of its middle. </summary>
    public float Off;
    /// <summary> How far it is from the middle of the road to its edge. </summary>
    public float Half;
    /// <summary> Like <see cref="S"/>, but all rounds together. </summary>
    public float Run;
    public float Along;
    public float Yaw;
    public float Top;
    public float Boost;
    public float Nitro;
    /// <summary> How long the slide is held already. </summary>
    public float Charge;
    public float Spin;
    public float Big;
    public int Slide;
    public int Ramp;
    public bool InAir;
    public bool Umbrella;
    public bool Done;
    public int Laps;
    public double Time;
    public Vector3 At;
}

/// <summary>
/// Drives copies of a kart of the plugin Slappy and Grabby with its own rules, to see what would happen. The real kart is never
/// changed. Do not keep it when the race is over, because the plugin could not be unloaded then.
/// </summary>
public sealed class RaceSim
{
    private const BindingFlags AllMembers = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    /// <summary> The rules go in steps of this length, in seconds. </summary>
    public const float StepTime = 1 / 60f;

    private readonly Func<object, object> _copy;
    private readonly Func<object, RaceState> _read;
    private readonly Action<object, RaceControls, bool> _step;
    private readonly Func<object, float> _toTop;

    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public RaceSim(object car)
    {
        try
        {
            var type = car.GetType();
            var from = Expression.Parameter(typeof(object));
            var kart = Expression.Convert(from, type);
            var track = FindMember(kart, "Track");
            _copy = Expression.Lambda<Func<object, object>>(Expression.Call(from, typeof(object).GetMethod("MemberwiseClone", AllMembers)!), from).Compile();
            _read = Expression.Lambda<Func<object, RaceState>>(Expression.MemberInit(Expression.New(typeof(RaceState)),
                typeof(RaceState).GetFields().Select(field => Expression.Bind(field, field.Name == nameof(RaceState.Half)
                    ? Expression.Call(track, "HalfAt", null, FindMember(kart, "S"))
                    : Expression.Convert(FindMember(kart, field.Name), field.FieldType)))), from).Compile();
            // Not a number if there is no jump, or if the trick was already done.
            _toTop = Expression.Lambda<Func<object, float>>(Expression.Coalesce(FindMember(kart, "ToTop"), Expression.Constant(float.NaN)), from).Compile();

            var controls = Expression.Parameter(typeof(RaceControls));
            var goes = Expression.Parameter(typeof(bool));
            var step = type.GetMethod("Step", AllMembers) ?? throw new MissingMethodException(type.Name, "Step");
            var parameters = step.GetParameters();
            _step = Expression.Lambda<Action<object, RaceControls, bool>>(
                Expression.Call(kart, step, [CreateInput(parameters[0].ParameterType, controls), goes, Expression.Constant(null, parameters[2].ParameterType),
                    .. parameters.Skip(3).Select(parameter => Expression.Constant(parameter.DefaultValue, parameter.ParameterType))]), from, controls, goes).Compile();
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException("The karts of the plugin work differently now.", ex);
        }
    }

    /// <summary> In newer versions of the plugin, some of it is in a part of the kart, for example what belongs to a jump. </summary>
    private static Expression FindMember(Expression kart, string name)
    {
        if (Has(kart.Type))
            return Expression.PropertyOrField(kart, name);

        var part = Array.Find(kart.Type.GetFields(AllMembers), field => !field.IsStatic && field.FieldType is { IsValueType: true, IsPrimitive: false } type
            && type.Assembly == kart.Type.Assembly && Has(type)) ?? throw new MissingMemberException(kart.Type.Name, name);
        return Expression.PropertyOrField(Expression.Field(kart, part), name);

        bool Has(Type type)
            => type.GetField(name, AllMembers) != null || type.GetProperty(name, AllMembers) != null;
    }

    private static Expression CreateInput(Type type, Expression controls)
    {
        return Expression.MemberInit(Expression.New(type), Bind("Gas", nameof(RaceControls.Gas)), Bind("Steer", nameof(RaceControls.Steer)),
            Bind("Slide", nameof(RaceControls.Slides)), Bind("Nitro", nameof(RaceControls.BurnsNitro)));

        MemberBinding Bind(string name, string own)
            => Expression.Bind(type.GetField(name, AllMembers) ?? throw new MissingFieldException(type.Name, name), Expression.Property(controls, own));
    }

    public object Copy(object car)
        => _copy(car);

    public RaceState Read(object car)
        => _read(car);

    /// <summary> How long until the highest point of a jump, or not a number if there is no trick to do. </summary>
    public float ReadTop(object car)
        => _toTop(car);

    /// <param name="hasStarted"> Whether the lights are out. </param>
    public void Step(object copy, RaceControls controls, bool hasStarted)
        => _step(copy, controls, hasStarted);
}
